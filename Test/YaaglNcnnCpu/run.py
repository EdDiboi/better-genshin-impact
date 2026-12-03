"""Require a numerical result from each isolated Wine process, including models omitted by the stock tests."""
from pathlib import Path
import os
import subprocess
import sys

failed = []
for case in sys.argv[1:]:
    try:
        result = subprocess.run([os.environ["YAAGL_WINE"], "YaaglProbe.exe", case], cwd=os.environ["PAYLOAD"],
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=220)
        log = result.stdout.decode(errors="replace")
        print(log, flush=True)
        if result.returncode or f"PASS ncnn CPU {case} in " not in log:
            failed.append(case)
    except subprocess.TimeoutExpired as exc:
        print((exc.stdout or b"").decode(errors="replace"), flush=True)
        print(f"Timed out in {case}", flush=True)
        failed.append(case)
        subprocess.run([str(Path(os.environ["YAAGL_WINE"]).parent / "wineserver"), "-k"], timeout=10)
if failed:
    sys.exit("Failed ncnn checks: " + ", ".join(failed))
