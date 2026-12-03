"""Run a normal Finder-style or explicit-folder launch against a synthetic game in a fresh prefix."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile
import time


def inspect_finder(native_log):
    print("Finder application stderr:", native_log.read_text(errors="replace") if native_log.exists() else "(empty)", flush=True)
    subprocess.run(["/usr/bin/pgrep", "-l", "BetterGIHost"])
    found = subprocess.run(["/usr/bin/pgrep", "-x", "BetterGIHost"], capture_output=True, text=True)
    for pid in found.stdout.split():
        sample = Path(os.environ["RUNNER_TEMP"]) / ("host-" + pid + ".sample")
        subprocess.run(["/usr/bin/sample", pid, "1", "1", "-file", sample], timeout=15)
        if sample.exists():
            trace = sample.read_text(errors="replace").splitlines()
            print("\n".join([line[:320] for line in trace if any(x in line for x in
                  ["runModal", "CGRequestScreenCaptureAccess", "CGPreflightScreenCaptureAccess", "OpenPanel", "finish(", "TCCAccessRequest", "NSApplication run"])][:28]))
    with tempfile.TemporaryDirectory() as temp:
        shot = Path(temp) / "desktop.png"
        if subprocess.run(["/usr/sbin/screencapture", "-x", shot], timeout=10).returncode == 0:
            print("Text visible on the synthetic desktop:", flush=True)
            subprocess.run([os.environ["DESKTOP_TEXT"], shot], timeout=25)
    print("Consent records for release host and screen service (read-only):", flush=True)
    result = subprocess.run(["/usr/bin/log", "show", "--last", "2m", "--info", "--style", "compact", "--predicate",
        'process == "tccd" AND (eventMessage CONTAINS[c] "org.bettergi.yaagl.capture" OR eventMessage CONTAINS[c] "kTCCServiceScreenCapture")'],
        capture_output=True, text=True, timeout=25)
    print("\n".join(result.stdout.splitlines()[-35:]), flush=True)


def main():
    host, root, mode = Path(sys.argv[1]), Path(sys.argv[2]), sys.argv[3]
    bundle = host.parents[2]
    payload = bundle.parent / "BetterGI"
    wine = next(w for w in [root / "wine/bin/wine64", root / "wine/bin/wine"] if w.is_file())
    prefix = root / "wineprefix"
    title, game = ("原神", "YuanShen") if mode == "explicit" else ("Genshin Impact", "GenshinImpact")
    assert not (payload / "User/config.json").exists()
    log = Path.home() / "Library/Logs/BetterGI for YAAGL/wine.log"
    assert not log.exists()
    env = dict(os.environ, WINEPREFIX=str(prefix), WINEESYNC="1")
    # The driver never starts the payload at BetterGI.exe. Only the signed app may invoke that path.
    with (Path(os.environ["RUNNER_TEMP"]) / "game.log").open("w") as output:
        game_proc = subprocess.Popen([wine, payload / (game + ".exe"), "--game", title],
                                     cwd=payload, env=env, stdout=output, stderr=subprocess.STDOUT)
        stop = payload / "yaagl-normal-launch.stop"
        try:
            marker = prefix / "drive_c/yaagl-normal-launch.game"
            for _ in range(450):
                if marker.exists():
                    break
                if game_proc.poll() is not None:
                    raise RuntimeError(f"Fixture exited with {game_proc.returncode}.")
                time.sleep(0.1)
            if not marker.exists():
                raise RuntimeError("The synthetic game did not create its same-prefix marker.")
            subprocess.run([os.environ["WINDOW_READY"], title], check=True, timeout=55)
            if mode == "explicit":
                command = [host, "--yaagl-data", root]
            elif mode == "finder":
                native_log = Path(os.environ["RUNNER_TEMP"]) / "finder-host.log"
                command = ["/usr/bin/open", "-n", "-W", "--stderr", native_log, bundle]
            else:
                command = [host]
            print(f"Launching {command!r} with one visible game from {prefix}.", flush=True)
            # These conflicting inherited values also check that direct invocation resolves the selected YAAGL installation.
            host_env = dict(os.environ, WINEPREFIX=str(prefix.parent / "unused"), WINEESYNC="0")
            proc = subprocess.Popen(command, env=host_env)
            try:
                end = time.monotonic() + 110
                inspected = False
                while time.monotonic() < end:
                    if proc.poll() is not None:
                        break
                    if log.exists() and " at YaaglNormalLaunch." in log.read_text(errors="replace"):
                        raise RuntimeError("Instrumented guest reported an exception.")
                    if mode == "finder" and not inspected and time.monotonic() > end - 65:
                        inspected = True
                        inspect_finder(native_log)
                    time.sleep(0.25)
                if proc.poll() != 0:
                    raise RuntimeError(f"Normal launch did not complete successfully (status {proc.poll()}).")
            finally:
                if proc.poll() is None:
                    proc.terminate()
                    proc.wait(timeout=8)
            lines = log.read_text(errors="replace")
            for expected, count in {
                "PASS ordinary launch:": 2,
                "PASS first-run config flushed": 1,
                "PASS replacement guest PID": 1,
                f"PASS production AcquireAsync selected {game} ({title})": 1,
                "PASS client rejected a mismatched HWND title and host rejected an unrelated capture token.": 1,
            }.items():
                if lines.count(expected) != count:
                    raise RuntimeError(f"Expected {count} occurrences of {expected!r}.")
            if game_proc.poll() is not None:
                raise RuntimeError("Game exited during companion restart.")
        finally:
            stop.touch()
            try:
                game_proc.wait(timeout=8)
            except subprocess.TimeoutExpired:
                game_proc.terminate()
                game_proc.wait(timeout=8)
            if log.exists():
                print(log.read_text(errors="replace"))
            if game_proc.returncode != 0:
                print((Path(os.environ["RUNNER_TEMP"]) / "game.log").read_text(errors="replace"))


if __name__ == "__main__":
    main()
