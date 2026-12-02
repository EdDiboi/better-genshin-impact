# BetterGI for YAAGL on Apple Silicon

This package pairs BetterGI's Windows x64 application with a native arm64 ScreenCaptureKit host. It uses the Wine executable and prefix that YAAGL already installed. It targets macOS 15 or later on Apple Silicon. A hosted Apple Silicon Mac passed capture and input tests against a Direct3D 11 window in YAAGL Wine. Running a logged-in Genshin session with the full BetterGI application remains the acceptance test.

## Installation

1. Install and initialize YAAGL for Genshin Impact. Start the game normally and confirm that it reaches a playable scene. The tested YAAGL selection is **Wine 11.0 DXMT (signed, with patches)**. It runs Windows x64 applications and requires Rosetta on Apple Silicon. Other YAAGL runtimes need separate validation.
2. Sign in to GitHub, open a **BetterGI for YAAGL** run and download the artifact from a successful Apple Silicon job. Its name is **BetterGI-YAAGL-arm64-macos-latest** or **BetterGI-YAAGL-arm64-macos-15**. Extract the downloaded ZIP, then extract the enclosed `BetterGI-YAAGL-arm64.zip`. [Builds and downloads](https://github.com/EdDiboi/better-genshin-impact/actions/workflows/yaagl-macos.yml?query=branch%3Afeature%2Fyaagl-macos)

   Place the extracted package in a writable folder, for example `~/Applications/BetterGI for YAAGL/`. Keep **BetterGI for YAAGL.app**, the **BetterGI** payload folder, and this README together. The payload includes the Windows Desktop runtime, OpenCV, ONNX Runtime, models and map assets.
3. Click inside the playable game window on the primary display and leave it open. Start **BetterGI for YAAGL.app**. If more than one Genshin edition is installed, select the running YAAGL edition. For a custom installation, choose the YAAGL **data** folder that contains both `wine/bin/` and `wineprefix/system.reg`. Standard data folders are in `~/Library/Application Support/` and are named `Yaagl OS`, `Yaagl` or `Yaagl Uni`.
4. Grant **BetterGI for YAAGL** access under System Settings → Privacy & Security → Screen & System Audio Recording. Quit and reopen the companion if macOS requests it. Development builds are ad-hoc signed. If Gatekeeper asks for approval after you try opening the app, review the build's origin and use macOS's per-app **Open Anyway** control if appropriate.
5. On BetterGI's Home page choose **macOS ScreenCaptureKit**, then open **Test Image Capture** and select the game window in the picker. Check that the preview shows the game, both top corners and the bottom of the HUD. Use normal foreground input and CPU inference initially. Return focus to the game after starting a task. Start with SDR and a 16:9 window such as 1920 × 1080. BetterGI requires a game client of at least 800 × 600.

If a standard YAAGL edition and a custom data folder coexist, you can select the custom prefix explicitly. Quit the companion, open Terminal in the extracted package folder, and replace the final argument with your YAAGL data folder.

```sh
open -a "./BetterGI for YAAGL.app" --args --yaagl-data "/absolute/path/to/your/YAAGL data"
```

If you copied an existing Windows configuration, the companion maps Windows compositor capture modes to ScreenCaptureKit. An explicitly selected BitBlt mode is retained. Choose **macOS ScreenCaptureKit** to capture the Metal-rendered game.

Close BetterGI before leaving the game or switching Wine runtimes. YAAGL waits for all processes in its prefix to exit. On upgrade, extract a fresh package alongside the old copy and migrate your backed-up `BetterGI/User` directory with BetterGI closed. Keep using the companion's packaged Windows payload when upgrading. The companion directs Windows application update checks back to the paired package and handles BetterGI's restart after changing inference settings.

## Fixture test on your Mac

Open Terminal in the extracted package folder. Close BetterGI and leave the game running through YAAGL. During gameplay YAAGL installs its chosen graphics libraries. The following fixture opens its own Direct3D 11 window under that renderer. Leave the test window in front while it runs.

```sh
"./BetterGI for YAAGL.app/Contents/MacOS/BetterGIHost" --self-test-d3d
```

A successful run prints passes for process discovery, colored frame markers, F8, a click at a known coordinate, the WPF preview, OCR, YOLO and the V8 engine. The click moves and resizes the test window, which exercises title-bar cropping and client coordinates. The test uses no game account or in-game input. The fixture also times 40 reads of its current 960 × 540 frame and prints the median and 95th percentile in milliseconds. This measures capture transfer and color conversion. It excludes game rendering, recognition and input response. Append the absolute YAAGL data folder as a final argument to choose a prefix explicitly.

Use `--self-test` for the same checks on a GDI test window without the Direct3D renderer. Both window tests require a logged-in desktop with Screen Recording access. Exit 77 means macOS withheld that permission. If macOS attributes the Terminal-launched test to Terminal, enable its corresponding permission and reopen Terminal. The independent `--test-pixels` check exercises native client cropping, padded rows and socket transfer without Wine or Screen Recording.

### Verify the game on your Mac

1. Open the companion normally with one visible game window on the primary display. In BetterGI's capture preview, compare the mini-map, the top-right HUD and the bottom of the game view against the window. Move and resize the game, then check again. Repeat at your normal Retina setting and resolution.
2. Enable a single trigger and test a nearby pickup and then a short dialogue. Observe whether returning focus to the game resumes foreground actions as expected.
3. Run one short route with known landmarks. Compare the game position, camera movement and clicks at the start and end. Expand testing to the other tasks you use after these checks pass.

For a failure report, include the first failing step, macOS version, YAAGL edition, Wine distribution and renderer, game language, window mode, resolution, Retina setting and BetterGI settings. Wine output is in `~/Library/Logs/BetterGI for YAAGL/wine.log`. BetterGI writes its application logs under `BetterGI/log/` in the extracted package.

### Edit a route

From **Map Pathing → Developer Tools → Recording Editor** (地图追踪 → 开发者工具 → 录制编辑器), the companion opens the bundled editor in the default macOS browser. You can also open `BetterGI/Assets/Map/Editor/index.html` directly. The map tiles and editor are packaged for offline use.

Select the same map in the editor and in BetterGI. After stopping a recording, BetterGI saves the timestamped route JSON under `BetterGI/User/AutoPathing/`. Import that file into the browser editor. Export the edited route, place the downloaded JSON in the same folder and use **Refresh** in BetterGI's map pathing list before running it. In Linux Wine, the real editor command handed the correct local file URL, including spaces in the package path, to the host browser. Chromium loaded the packaged page over loopback, decoded a map tile and round-tripped a route offline, retaining its map, coordinates, point types and edited description. Chrome on a hosted Apple Silicon Mac also loaded the local file URL, decoded a tile, and imported, edited and exported the route. Live point streaming and the embedded editor's test-run and host file controls require the WebView2 bridge.

### Browse the official script repository

1. Open **Script Repository** in BetterGI. Select the official CNB or GitHub channel and update its local copy. If Git is unavailable, use the dialog’s local ZIP import with the [official repository ZIP](https://r2-script.bettergi.com/github_mirror/main.zip).
2. Choose **官方在线仓库（bgi.sh）** to open the official online catalog in your Mac browser. Select a script and click **Subscribe** to copy its subscription link. Return focus to BetterGI’s main window and review the import prompt. The link names entries in your local copy of the repository. For a large selection, subscribe in smaller groups. [Official catalog](https://bgi.sh/)

A Linux Wine 10 test imported a repository ZIP and passed a host clipboard subscription through BetterGI’s real confirmation dialog. Confirming installed the Unicode-named script and saved one subscription. Cancelling preserved a local edit, and confirming a later copy restored the script. BetterGI uses its packaged MiSans font for this dialog and for toast notifications under the companion. The dedicated browser button appears for the official channels under the companion. **Open Repository** continues to use the embedded catalog. Custom repositories and embedded-only features still depend on WebView2.

## Architecture and supported scope

The YAAGL launcher resolves the Wine loader at `wine/bin/wine64` or `wine/bin/wine` and stores the per-edition prefix at `wineprefix`. Its Genshin game launch enables esync. The companion follows these conventions without patching the launcher, the Wine installation or game files. Launching both Windows applications in one prefix preserves Wine's process namespace, HWNDs, foreground state, keyboard and mouse input, and BetterGI's existing viewport and recognition code. YAAGL continues to own game launch and updates.

Upstream already supplies Wine-specific WPF software rendering and polling. A Wine-only build can use BitBlt for GDI surfaces. Capturing a native Metal-backed game through its GDI device context is unverified. Windows Graphics Capture and DWM shared surfaces rely on Windows compositor APIs. A native port would also need replacements for WPF, Windows input and hotkeys, WebView2, x64 native dependencies and numerous feature-level Windows calls. The companion keeps the Windows application and adds one capture implementation at the existing capture factory.

The app locates a unique visible window titled `Genshin Impact` or `原神`. BetterGI independently checks its chosen HWND's title. A loopback-only listener uses a random per-launch token. Each capture client supplies its client origin and dimensions in Win32 screen coordinates and the primary desktop size. The host converts the selected WindowServer window's bounds from display points to the same coordinate system. It recalculates this mapping when the Win32 client moves or resizes, and checks the native bounds again within 250 ms while capturing. This lets the crop settle if WindowServer reports a resize after Wine. ScreenCaptureKit delivers a shadow-free, cursor-free SDR BGRA surface scaled to the native window's dimensions in Wine pixels. The host keeps the latest complete frame, crops at the Win32 client origin, and sends packed rows only on request. The Windows client returns an owned BGR Mat and its screen-space client bounds to existing tasks. Idle frames reuse the last complete image. A resize recreates the stream. Each connection releases its stream on disconnect. Input remains in Wine through BetterGI’s Win32 calls. At application startup the companion build configures OpenCV to run each image operation on one thread. This setting applies within BetterGI; the game, ONNX Runtime and its inference thread settings are independent. The integration reads the selected window’s pixels.

## Verification and limits

| Area | Evidence and remaining checks |
| --- | --- |
| Package | Windows x64 self-contained payload compiled with .NET SDK 10.0.404. Apple Silicon and Intel macOS runners built and verified the ad-hoc ARM64 signature. The native crop/row-stride test passed on both runner architectures. The distributable targets Apple Silicon. On the hosted Intel runner Wine prefix initialization stalled before the fixture could start. Intel CI covers cross-building, signing and native pixel packing. |
| Process, capture, coordinates and input | On a hosted Apple Silicon Mac running macOS 26.7.2 and YAAGL Wine 11 under Rosetta, DXMT presented a Direct3D 11 swap chain on an Apple paravirtual Metal device. BetterGI located the fixture by process and title, read the ScreenCaptureKit frame, delivered F8 and a targeted click, followed a move and resize, and displayed the result in its WPF capture preview. The original 800 × 450 client at (64, 80) had a 32-point native title bar. The resized 960 × 540 client at (144, 130) retained the correct edge markers. The hosted desktop used 1× scaling. Physical Retina, fullscreen, other renderers and the actual game surface need live testing. [Apple Silicon test log](https://github.com/EdDiboi/better-genshin-impact/actions/runs/46976871930/job/143806718691) |
| Wine input on macOS 15 | On macOS 15.8.2, Wine rejected F8 with error 5 after all visible clients in a previous desktop had closed. The sender and fixture shared a Wine desktop, but it differed from the active input desktop. On the same hosted Mac, after that Wine server exited, a fresh session with a continuously open GUI window shared one input desktop. BetterGI then delivered F8 and the targeted click and captured the moved, enlarged and shrunken window. The comparison used an ordinary Wine window in place of the running game. [Same-run comparison](https://github.com/EdDiboi/better-genshin-impact/actions/runs/46990330675/job/143855282864) |
| Recognition | BetterGI's CPU PP-OCRv6 read the Chinese daily commission reward prompt and YOLO detected a petrified tree on packaged images in both Linux Wine 10 and YAAGL Wine 11 on Apple Silicon. OpenCV loaded a Chinese filename and ClearScript V8 accessed a .NET host object on both. The Windows executables declare UTF-8 as their process code page. In-game accuracy, language coverage and frame latency need measurement in the game. |
| Pickup, dialogue skip, teleport, cooking, eating, buying, forging and rewards | Existing triggers and assets are shipped. Each needs a live prompt, HUD layout and input check. |
| Combat, domains, bosses, fishing, wood, card game, music and input macros | Existing engines are shipped. Timing, camera motion, keyboard layout, repeat keys and foreground focus need real-game testing. |
| Pathing, maps, one-dragon, resin and script projects | Existing route logic and maps are shipped. The browser editor supports a JSON-file workflow, and the upstream replay suite exercised V8 on Apple Silicon. Map alignment in the game, timing, user-supplied projects and chained tasks need live tests. |
| Overlay, global hotkeys, recording, audio and counters | Window positioning, click-through, hotkey delivery, audio endpoints and PresentMon/ETW are unverified on macOS. Upstream Wine mode skips the global mouse/keyboard hooks used by some recording and macro features. |
| Web views and specialized Windows services | External browser paths are provided for the route editor and official catalog. Embedded browsing, media and web-cloud-game mode depend on WebView2, which the package does not install. In an isolated Linux Wine 10 prefix the WPF WebView2 control did not finish opening a local page with Microsoft's fixed x64 runtime 158.0.4370.45, with either default rendering or GPU rendering disabled. WPF ZIP import, clipboard confirmation and subscription persistence passed under Linux Wine. Verify the browser-to-clipboard handoff in your Mac’s default browser. RDP child sessions, Windows-only hardware metrics and GPU inference providers are unsupported by this integration. |
| HDR, other displays and background input | The native capture path outputs SDR. BetterGI uses primary-display coordinates in multiple input paths, so keep the game on the primary display. Background PostMessage, HDR correctness, multiple simultaneous game windows and custom window titles are outside the verified scope. |

A comparison on macOS 15.8.2 reproduced a stall during recorded fishing bait recognition with OpenCV’s default three threads. During the stall, four threads sampled inside Wine’s process write barrier. The same Mac finished the suite in 152 s with one OpenCV thread. On macOS 26, a repeated fishing recognition test reproduced the stall with the default setting. With one thread that Mac completed 112 repeated recognition cases and the full suite. The companion applies this through OpenCV’s API before starting tasks. The replay harness uses the same setting. [OpenCV comparison and diagnostics](https://github.com/EdDiboi/better-genshin-impact/actions/runs/46994266181)

Linux x64 Wine 10 and Apple Silicon macOS with YAAGL Wine 11 each ran all upstream game-task and script tests using the pinned recorded-game asset submodule. **Each run recorded 705 passes, nine upstream skips and zero failures**. The passes covered quest voice (408), resin handling (70), fishing (54), combat (49), music parsing (28), localization (27), resin planning (21), game UI models (12), V8 script execution (11), task waiting (6), asset caching (5), pathing results (4), domains (4), display geometry (3), solo task state (2) and grid icons (1). The skips covered six artifact salvage cases, two grid cases and one fishing case. These include recognition on recorded images, parsers, cancellation and mocked input or network services. Live voice/audio, input timing and real-game actions still need testing. Without the process-local UTF-8 manifest, eleven cases in the initial 169-case subset failed on Chinese asset paths.

Linux Wine component tests also exercised production window and UI code.

- BetterGI's production window acquisition found a separate test process named `GenshinImpact` with a 1088 × 612 client. Its Win32 input backend sent F8 and a targeted click. Its Mac capture client observed the resulting pixels over the synthetic transport. The GDI and Direct3D checks also passed.
- A fresh-profile `YaaglProbe.exe --layout` run loaded the real WPF resources, created BetterGI’s main window handle and its Home page through dependency injection, and found the macOS capture mode in the selector. This probe writes first-run configuration, so CI uses a disposable payload. Separate checks covered the administrator-role query, root instance named pipe, configuration loading and graceful restart. Full application startup and an interactive game session remain part of Mac acceptance.

Another 295 upstream cases passed under Linux Wine 10 with zero failures or skips. The 252 offline cases covered hotkeys, input mapping, template matching, geometry, IPC, and scheduling. The remaining 43 ran CPU PP-OCRv6 on generated text in English, French, Italian, Simplified Chinese and Traditional Chinese.

To reproduce the upstream replay suite with a configured Wine runtime, set `WINEPREFIX` and run `Platforms/YAAGL/replay-tests.sh /absolute/new/test-build /absolute/path/to/wine` from the checkout. It builds a dedicated xUnit host and uses upstream tests, assertions and skip rules.

If discovery fails, check the game title, the selected region/prefix, and whether another BetterGI instance is open. If only capture fails, recheck the companion's Screen Recording permission and the selected capture mode. If the preview works but input fails, return focus to the game. If Wine reports error 5 with zero accepted events, close BetterGI and the game normally, let YAAGL finish the session, then start the game first and reopen the companion. To isolate lingering input problems, run the Direct3D fixture with the game still open. A rejected SendInput call reports the accepted event count and the Win32 error code. The fixture also reports its foreground window and the Wine desktops of the sender and target. Include those lines with the Wine version in a failure report. After restarting the game, exit and reopen the companion to select the new native window.

## Rebuild

Use macOS 15 or later on Apple Silicon with Xcode Command Line Tools, .NET SDK 10.0.404, Node.js 22, npm, Python 3 and Git. Run from the BetterGI checkout. Use a new output directory for each build.

```sh
out="$PWD/out/BetterGI for YAAGL"
Platforms/YAAGL/build-payload.sh "$out"
Platforms/YAAGL/build-host.sh "$out"
cp Platforms/YAAGL/README.md "$out/README.md"
ditto -c -k --keepParent "$out" "$PWD/out/BetterGI-YAAGL-arm64.zip"
```

The payload script builds both executables, resolves the asset NuGets specified in the project and builds the two web views from pinned Git revisions and npm lockfiles. The native host links only system frameworks. Set `SIGN_IDENTITY` to a local signing identity to replace the default ad-hoc signature. CI builds on Apple Silicon (`macos-latest` and `macos-15`) and Intel (`macos-15-intel`). CI extracts the ZIP, checks its contents and the extracted app’s ARM64 signature, and runs the fixtures from the extracted directory. The workflow summary records the archive’s SHA-256. All three jobs exercise native pixel packing. The two Apple Silicon jobs run the fixtures and replays against checksum-pinned YAAGL Wine and DXMT. For the capture and input check, the workflow keeps an ordinary Wine GUI window open in the disposable prefix to reproduce the lifetime of a running game. Both Apple Silicon jobs publish the installable archive. The macOS 15 artifact is retained for seven days. Check the actual step logs for Screen Recording consent and Metal availability when inspecting a new run. The workflow records a skipped capture fixture if the runner lacks consent.

For an upstream merge, check the BetterGI capture factory and Win32 client geometry, YAAGL loader and prefix conventions, and the pinned web view revisions in `web-assets.py`. If advancing the map revision, recheck `map-browser.patch` against the editor’s embedded and external file handling. Rerun the Mac fixture and replay suite before distributing an updated package.
