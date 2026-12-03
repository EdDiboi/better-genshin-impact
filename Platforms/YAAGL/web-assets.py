"""Build the two web views shipped by upstream's Windows release workflow."""
import json
import pathlib
import shutil
import subprocess
import sys
import tempfile
from urllib.parse import urlparse

VIEWS = (
    ("huiyadanli/bettergi-map", "2bb47942c62b18bb686679d18b49be6551b52c3f", "Map/Editor"),
    ("zaodonganqi/bettergi-script-web", "f7108af46ad08e1122380198b893c2d42f3ba077", "Web/ScriptRepo"),
)


def build(payload):
    npm = shutil.which("npm")
    if not npm:
        raise SystemExit("npm is required")
    for repo, commit, destination in VIEWS:
        with tempfile.TemporaryDirectory() as checkout:
            root = pathlib.Path(checkout)
            def run(*args):
                subprocess.run(args, cwd=root, check=True)
            run("git", "init", "-q")
            run("git", "fetch", "-q", "--depth=1", "https://github.com/" + repo, commit)
            run("git", "checkout", "-q", "--detach", "FETCH_HEAD")
            if destination == "Map/Editor":
                # Keep the inlined map tiles and use upstream's browser file picker
                # and JSON download when the WebView2 host objects are absent.
                run("git", "apply", str(pathlib.Path(__file__).resolve().with_name("map-browser.patch")))
            # Some upstream lock entries reference regional HTTP mirrors. Retain the
            # pinned versions and integrity hashes and use the canonical npm tarballs.
            path = root / "package-lock.json"
            lock = json.loads(path.read_text(encoding="utf-8"))
            for key, pkg in lock["packages"].items():
                if urlparse(pkg.get("resolved", "")).hostname in {"registry.npmmirror.com", "mirrors.cloud.tencent.com"}:
                    if not pkg.get("integrity"):
                        raise ValueError("Missing integrity for " + key)
                    name = key.split("node_modules/")[-1]
                    filename = name.split("/")[-1] + "-" + pkg["version"] + ".tgz"
                    pkg["resolved"] = f"https://registry.npmjs.org/{name}/-/{filename}"
            path.write_text(json.dumps(lock), encoding="utf-8")
            run(npm, "ci", "--no-audit", "--no-fund")
            run(npm, "run", "build:single")
            if not (root / "dist/index.html").is_file():
                raise RuntimeError("Missing web view for " + repo)
            shutil.copytree(root / "dist", payload / "Assets" / destination, dirs_exist_ok=True)


if __name__ == "__main__":
    build(pathlib.Path(sys.argv[1]).resolve())
