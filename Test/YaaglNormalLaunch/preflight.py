"""Exercise native launcher rejections before starting the first positive guest on a hosted Mac."""

from contextlib import contextmanager
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time


WINE_ERROR = "Initialize Wine by launching the game in YAAGL first. Select the folder containing wine and wineprefix."
PAYLOAD_ERROR = "Move the extracted package to a writable folder and select its BetterGI directory."
WINDOW_ERROR = "Start Genshin Impact through YAAGL and leave exactly one game window visible, then reopen BetterGI."

# Confirm each test window's own ID, title, layer and on-screen visibility in WindowServer.
WINDOW_SOURCE = r"""
#import <Cocoa/Cocoa.h>
#import <CoreGraphics/CoreGraphics.h>

int main(int argc, const char *argv[]) {
    @autoreleasepool {
        [NSApplication sharedApplication];
        [NSApp setActivationPolicy:NSApplicationActivationPolicyAccessory];
        [NSApp finishLaunching];
        NSMutableArray<NSWindow *> *windows = [NSMutableArray array];
        for (int i = 1; i < argc; i++) {
            NSWindow *window = [[NSWindow alloc] initWithContentRect:NSMakeRect(70 + i * 140, 150, 130, 100)
                styleMask:NSWindowStyleMaskTitled backing:NSBackingStoreBuffered defer:NO];
            window.title = [NSString stringWithUTF8String:argv[i]];
            [windows addObject:window];
            [window orderFrontRegardless];
        }
        [NSTimer scheduledTimerWithTimeInterval:0.2 repeats:YES block:^(NSTimer *timer) {
            NSArray *info = CFBridgingRelease(CGWindowListCopyWindowInfo(
                kCGWindowListOptionOnScreenOnly | kCGWindowListExcludeDesktopElements, kCGNullWindowID));
            for (NSWindow *window in windows) {
                BOOL found = NO;
                for (NSDictionary *entry in info) {
                    if ([entry[(__bridge NSString *)kCGWindowNumber] integerValue] == window.windowNumber &&
                        [entry[(__bridge NSString *)kCGWindowLayer] integerValue] == 0 &&
                        [entry[(__bridge NSString *)kCGWindowName] isEqualToString:window.title]) {
                        found = YES;
                        break;
                    }
                }
                if (!found) return;
            }
            for (NSWindow *window in windows)
                fprintf(stdout, "WindowServer confirmed normal-layer window %ld, title %s\n", (long)window.windowNumber,
                    window.title.UTF8String);
            puts("WINDOWS READY");
            fflush(stdout);
            [timer invalidate];
        }];
        [NSApp run];
    }
    return 0;
}
"""


@contextmanager
def observed_process(args, transcript):
    with transcript.open("wb") as output:
        proc = subprocess.Popen(args, stdout=output, stderr=subprocess.STDOUT)
        try:
            yield proc
        finally:
            if proc.poll() is None:
                # The host is waiting for a human to acknowledge NSAlert. Terminate only our child.
                proc.terminate()
                try:
                    proc.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait(timeout=5)


def expect_line(proc, transcript, expected):
    until = time.monotonic() + 40
    while time.monotonic() < until:
        lines = transcript.read_text(errors="replace").splitlines()
        if expected in lines:
            print("\n".join(lines), flush=True)
            return
        if proc.poll() is not None:
            break
        time.sleep(0.1)
    raise RuntimeError(f"Missing {expected!r} from {proc.args[0]}. Output:\n{transcript.read_text(errors='replace')}")


def main():
    host, root = (Path(x).resolve(strict=True) for x in sys.argv[1:])
    if sys.platform != "darwin" or os.environ.get("RUNNER_ENVIRONMENT") != "github-hosted":
        raise RuntimeError("This test targets a fresh GitHub-hosted Mac desktop.")
    wine_log = Path.home() / "Library/Logs/BetterGI for YAAGL/wine.log"
    if wine_log.exists():
        raise RuntimeError("Run before the first normal host launch on this disposable Mac.")
    bundle = host.parents[2]
    guest = bundle.parent / "BetterGI/BetterGI.exe"
    if not guest.is_file() or not (root / "wineprefix/system.reg").is_file():
        raise RuntimeError("Expected an adjacent instrumented payload and initialized disposable Wine prefix.")

    with tempfile.TemporaryDirectory(prefix="yaagl-negative-") as folder:
        work = Path(folder)
        def reject(label, selected_root, expected, executable=host):
            transcript = work / (label + ".log")
            with observed_process([executable, "--yaagl-data", selected_root], transcript) as proc:
                expect_line(proc, transcript, expected)
            if wine_log.exists():
                raise RuntimeError(f"{label}: launcher created wine.log before rejecting this case.")
            print(f"PASS {label}: observed native rejection before guest launch.", flush=True)

        no_prefix = work / "missing-prefix"
        no_prefix.mkdir()
        (no_prefix / "wine").symlink_to(root / "wine", target_is_directory=True)
        reject("missing-prefix", no_prefix, WINE_ERROR)

        no_loader = work / "missing-loader"
        no_loader.mkdir()
        (no_loader / "wineprefix").symlink_to(root / "wineprefix", target_is_directory=True)
        reject("missing-loader", no_loader, WINE_ERROR)

        # Exercise the normal writable-directory check only in a second, isolated package layout.
        layout = work / "read-only-layout"
        layout.mkdir()
        copy = layout / bundle.name
        subprocess.run(["ditto", str(bundle), str(copy)], check=True)
        subprocess.run(["codesign", "--verify", "--strict", str(copy)], check=True)
        payload = layout / "BetterGI"
        payload.mkdir()
        shutil.copyfile(guest, payload / "BetterGI.exe")
        payload.chmod(0o555)
        try:
            reject("unwritable-payload", root, PAYLOAD_ERROR, copy / host.relative_to(bundle))
        finally:
            payload.chmod(0o755)

        source = work / "windows.m"
        source.write_text(WINDOW_SOURCE)
        helper = work / "windows"
        subprocess.run(["xcrun", "clang", "-fobjc-arc", str(source), "-framework", "Cocoa", "-framework",
                        "CoreGraphics", "-o", str(helper)], check=True)
        cases = {"near-miss-title": ["Genshin Impact QA"], "duplicate-title": ["Genshin Impact", "Genshin Impact"]}
        for label, titles in cases.items():
            transcript = work / (label + "-windows.log")
            with observed_process([helper, *titles], transcript) as windows:
                expect_line(windows, transcript, "WINDOWS READY")
                reject(label, root, WINDOW_ERROR)


if __name__ == "__main__":
    main()
