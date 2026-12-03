"""Run a normal Finder-style or explicit-folder launch against a synthetic game in a fresh prefix."""
from pathlib import Path
import os
import subprocess
import sys
import time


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
                command = ["/usr/bin/open", "-n", "-W", bundle]
            else:
                command = [host]
            print(f"Launching {command!r} with one visible game from {prefix}.", flush=True)
            # These conflicting inherited values also check that direct invocation resolves the selected YAAGL installation.
            host_env = dict(os.environ, WINEPREFIX=str(prefix.parent / "unused"), WINEESYNC="0")
            proc = subprocess.Popen(command, env=host_env)
            try:
                end = time.monotonic() + 100
                while time.monotonic() < end:
                    if proc.poll() is not None:
                        break
                    if log.exists() and " at YaaglNormalLaunch." in log.read_text(errors="replace"):
                        raise RuntimeError("Instrumented guest reported an exception.")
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
