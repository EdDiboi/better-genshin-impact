"""Run one Wine replay and collect evidence if its test cases stop progressing."""

import argparse
import os
from pathlib import Path
import selectors
import signal
import subprocess
import sys
import time


def capture(command, timeout=10):
    try:
        result = subprocess.run(command, text=True, errors="replace", stdout=subprocess.PIPE,
                                stderr=subprocess.STDOUT, timeout=timeout, check=False)
        return result.stdout.rstrip()
    except (OSError, subprocess.TimeoutExpired) as exc:
        return str(exc)


def processes(leader):
    """Include Wine children in their new process group and detached Wine targets."""
    output = capture(["ps", "-axo", "pid=,ppid=,pgid=,%cpu=,rss=,etime=,command="])
    rows = []
    target = leader
    for line in output.splitlines():
        fields = line.split(None, 6)
        if len(fields) != 7 or not all(v.isdecimal() for v in fields[:3]):
            continue
        pid, _, group = map(int, fields[:3])
        command = fields[-1].lower()
        is_replay = "yaaglreplay.exe" in command and "replay-watch.py" not in command
        is_wine_target = is_replay and ("wine" in command.split()[0] or command.startswith("yaaglreplay.exe"))
        if group == leader or is_wine_target or command.split()[0].endswith("/wineserver"):
            rows.append(line.strip())
        if is_wine_target and (pid == leader or target == leader):
            target = pid
    return ["PID PPID PGID %CPU RSS_KiB ELAPSED COMMAND", *rows], target


def diagnose(leader, output, report):
    rows, target = processes(leader)
    report("\n".join(rows))
    if sys.platform != "darwin":
        return
    for name, command in (("vm-stat", ["vm_stat"]), ("swap", ["sysctl", "vm.swapusage"])):
        result = capture(command)
        (output / (name + ".txt")).write_text(result + "\n", encoding="utf-8")
        report(result)
    path = output / f"sample-{target}.txt"
    report(f"Sampling PID {target} for 5 s")
    report(capture(["sample", str(target), "5", "1", "-file", str(path)], timeout=18))
    if path.is_file():
        report("\n".join(path.read_text(errors="replace").splitlines()[:60]))


def stop_group(proc):
    try:
        os.killpg(proc.pid, signal.SIGTERM)
        time.sleep(1)
        os.killpg(proc.pid, signal.SIGKILL)
    except ProcessLookupError:
        pass
    proc.wait(timeout=5)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wine", type=Path)
    parser.add_argument("executable", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--idle-seconds", type=float, default=90)
    parser.add_argument("--boot-seconds", type=float, default=180)
    parser.add_argument("--limit-seconds", type=float, default=900)
    args = parser.parse_args()
    exe = args.executable.resolve(strict=True)
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    started = time.monotonic()
    last_progress = started
    next_snapshot = started + 30
    last_event = ""
    last_started = ""
    with (output / "replay.log").open("w", encoding="utf-8", buffering=1) as log:
        def report(message):
            print(message, flush=True)
            print(message, file=log)

        def consume(raw):
            nonlocal last_progress, last_event, last_started
            line = raw.decode("utf-8", errors="replace").rstrip("\r")
            report(line)
            if line.startswith(("START ", "PASS ", "FAIL ", "SKIP ", "TOTAL ")):
                last_progress = time.monotonic()
                last_event = line
                if line.startswith("START "):
                    last_started = line

        proc = subprocess.Popen([str(args.wine.resolve(strict=True)), str(exe)], cwd=exe.parent,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, bufsize=0,
                                start_new_session=True)
        report(f"Replay PID {proc.pid}, executable {exe}")
        with proc.stdout as stream, selectors.DefaultSelector() as selector:
            selector.register(stream, selectors.EVENT_READ)
            pending = b""
            try:
                while True:
                    # Subprocesses in the Wine prefix may inherit the output pipe. The
                    # launched replay's exit status is authoritative even if they stay alive.
                    status = proc.poll()
                    if selector.get_map():
                        ready = selector.select(0 if status is not None else 1)
                        if ready:
                            block = os.read(stream.fileno(), 65536)
                            if block:
                                lines = (pending + block).split(b"\n")
                                pending = lines.pop()
                                for line in lines:
                                    consume(line)
                            else:
                                selector.unregister(stream)
                        elif status is not None:
                            selector.unregister(stream)
                    elif status is None:
                        time.sleep(0.2)
                    if status is not None and not selector.get_map():
                        if pending:
                            consume(pending)
                        report(f"Replay finished in {time.monotonic() - started:.1f} s with status {status}")
                        return status if status >= 0 else 128 - status
                    now = time.monotonic()
                    if now >= next_snapshot:
                        rows, _ = processes(proc.pid)
                        report(f"At {now - started:.1f} s\n" + "\n".join(rows))
                        next_snapshot = now + 30
                    idle_limit = args.idle_seconds if last_event else args.boot_seconds
                    if now - last_progress >= idle_limit or now - started >= args.limit_seconds:
                        report(f"Replay watchdog expired at {now - started:.1f} s, "
                               f"{now - last_progress:.1f} s since progress. Last case event: {last_event or '(none)'}")
                        report(f"Last started test: {last_started or '(none)'}")
                        diagnose(proc.pid, output, report)
                        stop_group(proc)
                        return 124
            finally:
                if proc.poll() is None:
                    stop_group(proc)


if __name__ == "__main__":
    sys.exit(main())
