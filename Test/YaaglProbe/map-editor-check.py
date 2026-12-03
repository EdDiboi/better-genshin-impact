"""Exercise the packaged offline route editor in a browser without a WebView2 bridge."""

import argparse
import json
from contextlib import contextmanager
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from threading import Thread
from urllib.parse import quote

from playwright.sync_api import expect, sync_playwright


@contextmanager
def editor_url(path, serve):
    """Use the real file URL by default, or loopback for browsers with file URL restrictions."""
    if not serve:
        yield path.as_uri()
        return

    handler = partial(SimpleHTTPRequestHandler, directory=str(path.parent))
    with ThreadingHTTPServer(("127.0.0.1", 0), handler) as server:
        thread = Thread(target=server.serve_forever)
        thread.start()
        try:
            yield f"http://127.0.0.1:{server.server_port}/{quote(path.name)}"
        finally:
            server.shutdown()
            thread.join()


def check_editor(url, browser_path):
    """Load an embedded tile, import two route points, edit the metadata and export the JSON."""
    positions = [
        {"id": 1, "x": 20, "y": 30, "type": "teleport"},
        {"id": 2, "x": 22, "y": 33, "type": "path"},
    ]
    route = {"info": {"name": "route-roundtrip", "map_name": "Teyvat"}, "positions": positions}
    with sync_playwright() as playwright:
        browser = playwright.chromium.launch(executable_path=str(browser_path))
        page = browser.new_page(accept_downloads=True, locale="zh-CN")
        page.goto(url, wait_until="load", timeout=60_000)
        # From here on all tiles and editing code must work offline.
        page.context.set_offline(True)
        page.wait_for_function("""Array.from(document.querySelectorAll('img.leaflet-tile')).some(
            tile => tile.src.startsWith('data:image/') && tile.complete && tile.naturalWidth > 0
        )""")
        print("PASS packaged offline map tiles", flush=True)

        with page.expect_file_chooser() as chooser:
            page.get_by_role("button", name="导入", exact=True).first.click()
        chooser.value.set_files({
            "name": "route-roundtrip.json",
            "mimeType": "application/json",
            "buffer": json.dumps(route).encode(),
        })
        expect(page.locator(".current-route .route-count")).to_have_text("2 点")
        page.get_by_role("button", name="导出路线", exact=True).first.click()
        modal = page.locator(".arco-modal").filter(has_text="导出路径")
        modal.get_by_placeholder("请输入描述").fill("Mac route editor check")
        with page.expect_download() as download:
            modal.get_by_role("button", name="确定", exact=True).click()
        exported = json.loads(download.value.path().read_text(encoding="utf-8"))
        assert download.value.suggested_filename == "route-roundtrip.json"
        assert exported["info"]["description"] == "Mac route editor check"
        assert exported["info"]["map_name"] == "Teyvat"
        assert [
            (p["x"], p["y"], p["type"]) for p in exported["positions"]
        ] == [(20, 30, "teleport"), (22, 33, "path")]
        print("PASS browser route file import, edit and JSON download", flush=True)
        browser.close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("editor", type=Path, help="packaged Assets/Map/Editor/index.html")
    parser.add_argument("chrome", type=Path, help="path to the Chrome or Chromium executable")
    parser.add_argument("--serve", action="store_true", help="serve this file over loopback")
    args = parser.parse_args()
    with editor_url(args.editor.resolve(strict=True), args.serve) as url:
        check_editor(url, args.chrome)
