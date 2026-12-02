# BetterGI for YAAGL on Apple Silicon

This package pairs BetterGI's Windows x64 application with a native arm64 ScreenCaptureKit host. It uses the Wine executable and prefix that YAAGL already installed. The minimum host OS is macOS 15. Live Genshin gameplay on Apple Silicon still needs verification.

## Installation

1. Install and initialize YAAGL for Genshin Impact. Start the game normally and confirm that it reaches a playable scene. Use a Wine runtime capable of running Windows x64 applications. The x86-64 YAAGL Wine distributions require Rosetta on Apple Silicon.
2. Extract the complete BetterGI package to a writable folder, for example `~/Applications/BetterGI for YAAGL/`. Keep **BetterGI for YAAGL.app**, the **BetterGI** payload folder, and this README together. The payload includes the Windows Desktop runtime, OpenCV, ONNX Runtime, models and map assets.
3. Leave one game window visible on the primary display. Start **BetterGI for YAAGL.app**. If more than one Genshin edition is installed, select the running YAAGL edition. For a custom installation, choose the YAAGL **data** folder that contains both `wine/bin/` and `wineprefix/system.reg`. Standard data folders are in `~/Library/Application Support/` and are named `Yaagl OS`, `Yaagl` or `Yaagl Uni`.
4. Grant **BetterGI for YAAGL** Screen Recording access under System Settings → Privacy & Security. Quit and reopen the companion if macOS requests it. Development builds are ad-hoc signed. If Gatekeeper asks for approval after you try opening the app, review the build's origin and use macOS's per-app **Open Anyway** control if appropriate.
5. On BetterGI's Home page choose **macOS ScreenCaptureKit**, then use its capture test. Check that the preview shows the game, both top corners and the bottom of the HUD. Use normal foreground input and CPU inference initially. Return focus to the game after starting a task. Use SDR and a 16:9 window such as 1920 × 1080 for initial validation.

Close BetterGI before leaving the game or switching Wine runtimes. YAAGL waits for all processes in its prefix to exit. On upgrade, extract a fresh package alongside the old copy and migrate your backed-up `BetterGI/User` directory with BetterGI closed. Keep using the companion's packaged Windows payload when upgrading. The companion directs Windows application update checks back to the paired package and handles BetterGI's restart after changing inference settings.

## Fixture test on your Mac

Close BetterGI first. Open Terminal in the extracted package folder and run the following command. The fixture uses a temporary blue, green and red window; leave it in the foreground while the test sends F8 and clicks a known client coordinate.

```sh
"./BetterGI for YAAGL.app/Contents/MacOS/BetterGIHost" --self-test
```

For a rendering test closer to the game, replace `--self-test` with `--self-test-d3d`. Keep the game running behind the fixture for this variant, since YAAGL installs its selected graphics libraries for the lifetime of the game. This draws the same changing pattern through a real Direct3D 11 swap chain in the selected Wine renderer, then checks it through the native ScreenCaptureKit path. You can append the absolute path to your YAAGL data folder to either command. This uses the selected prefix to open a synthetic game window, attach by process, capture with ScreenCaptureKit, send input, check client coordinates before and after moving and resizing, show a frame in BetterGI’s WPF capture-test window, and run the packaged OCR and YOLO models. For a native check without a game, Wine, or Screen Recording consent, run the same companion executable with `--test-pixels`. It verifies client cropping and row padding in a Core Video buffer over a socket. The console prints individual passes and returns a nonzero exit code on failure. Exit 77 means the process lacks Screen Recording permission. macOS can attribute a Terminal-launched test to Terminal. Automated tests require a logged-in desktop. This fixture does not require a game account.

For live acceptance, use BetterGI's capture test while moving or resizing the game window. Compare recognizable HUD details at the edges with the preview. Try an isolated pickup prompt, a short dialogue, then one short route with known landmarks. Confirm that switching focus pauses foreground actions. Record macOS version, YAAGL channel and Wine version, renderer, game language and resolution, Retina setting, BetterGI settings and the first failing feature. Test further tasks individually before unattended use.

## Architecture and supported scope

The YAAGL launcher resolves the Wine loader at `wine/bin/wine64` or `wine/bin/wine` and stores the per-edition prefix at `wineprefix`. Its Genshin game launch enables esync. The companion follows these conventions without patching the launcher, the Wine installation or game files. Launching both Windows applications in one prefix preserves Wine's process namespace, HWNDs, foreground state, keyboard and mouse input, and BetterGI's existing viewport and recognition code. YAAGL continues to own game launch and updates.

Upstream already supplies Wine-specific WPF software rendering and polling. A Wine-only build can use BitBlt for GDI surfaces. Capturing a native Metal-backed game through its GDI device context is unverified. Windows Graphics Capture and DWM shared surfaces rely on Windows compositor APIs. A native port would also need replacements for WPF, Windows input and hotkeys, WebView2, x64 native dependencies and numerous feature-level Windows calls. The companion keeps the Windows application and adds one capture implementation at the existing capture factory.

The app locates a unique visible window titled `Genshin Impact` or `原神`. BetterGI independently checks its chosen HWND's title. A loopback-only listener uses a random per-launch token. Each capture client supplies its client origin and dimensions in Win32 screen coordinates and the primary desktop size. The host converts the selected WindowServer window's bounds from display points to the same coordinate system. It recalculates this mapping when the client moves or resizes. ScreenCaptureKit delivers a shadow-free, cursor-free SDR BGRA surface scaled to the native window's dimensions in Wine pixels. The host keeps the latest complete frame, crops at the Win32 client origin, and sends packed rows only on request. The Windows client returns an owned BGR Mat and its screen-space client bounds to existing tasks. Idle frames reuse the last complete image. A resize recreates the stream. Each connection releases its stream on disconnect. There is no game-memory reader or native input service.

## Verification and limits

| Area | Evidence and remaining checks |
| --- | --- |
| Package | Windows x64 self-contained payload compiled with .NET SDK 10.0.404. Apple Silicon and Intel macOS runners built and verified the ad-hoc ARM64 signature. The native crop/row-stride test passed on both runner architectures. The download is a development build pending hardware acceptance. |
| Process, coordinates and input | Linux x64 Wine 10 fixture verified process/title discovery, BGRA-to-BGR conversion, absolute client origin, keyboard delivery, position-targeted click, movement and resize using the production Windows capture client with a synthetic server. The same capture-and-input checks passed with a D3D11 test window on Linux Wine. Its swap chain passed buffer readback, presentation and resize. The GDI backend also passed against a fixture window, and the real WPF preview displayed a client-sized frame. Native screen permission, macOS title bars, Metal frames, Rosetta input and Retina scaling require the Mac fixture. |
| Recognition | BetterGI's CPU PP-OCRv6 and YOLO loaders ran on real packaged test images under Linux Wine and YAAGL Wine 11 on an Apple Silicon runner. Both also passed the V8 and Unicode filename checks. The YAAGL Windows executables declare UTF-8 as their process code page for Unicode OpenCV paths. In-game OCR, localization, model latency and template accuracy remain to be measured on Apple Silicon. |
| Pickup, dialogue skip, teleport, cooking, eating, buying, forging and rewards | Existing triggers and assets are shipped. Each needs a live prompt, HUD layout and input check. |
| Combat, domains, bosses, fishing, wood, card game, music and input macros | Existing engines are shipped. Timing, camera motion, keyboard layout, repeat keys and foreground focus need real-game testing. |
| Pathing, maps, one-dragon, resin and script projects | Existing route logic and maps are shipped. ClearScript V8 evaluated JavaScript with a .NET host object in Linux Wine. Map alignment, input timing, actual script projects and chained tasks need Mac tests. |
| Overlay, global hotkeys, recording, audio and counters | Window positioning, click-through, hotkey delivery, audio endpoints and PresentMon/ETW are unverified on macOS. Upstream Wine mode skips the global mouse/keyboard hooks used by some recording and macro features. |
| Web views and specialized Windows services | The two web frontends are included. Embedded map/editor, script browser, embedded media and web-cloud-game mode depend on WebView2. This package does not provision it. In an isolated Linux Wine 10 prefix the WPF WebView2 control did not finish opening a local page with Microsoft's fixed x64 runtime 158.0.4370.45, with either default rendering or GPU rendering disabled. Native WPF script ZIP import remains available for Mac testing. RDP child sessions, Windows-only hardware metrics and GPU inference providers are unsupported by this integration. |
| HDR, other displays and background input | The native capture path outputs SDR. BetterGI uses primary-display coordinates in multiple input paths, so keep the game on the primary display. Background PostMessage, HDR correctness, multiple simultaneous game windows and custom window titles are outside the verified scope. |

Linux x64 Wine 10 and Apple Silicon macOS with YAAGL Wine 11 each ran all upstream game-task and script tests using the pinned recorded-game asset submodule. **Each run recorded 705 passes, nine upstream skips and zero failures**. The passes covered quest voice (408), resin handling (70), fishing (54), combat (49), music parsing (28), localization (27), resin planning (21), game UI models (12), V8 script execution (11), task waiting (6), asset caching (5), pathing results (4), domains (4), display geometry (3), solo task state (2) and grid icons (1). The skips covered six artifact salvage cases, two grid cases and one fishing case. These include recognition on recorded images, parsers, cancellation and mocked input or network services. Live voice/audio, input timing and real-game actions still need testing. Without the process-local UTF-8 manifest, eleven cases in the initial 169-case subset failed on Chinese asset paths.

A separate Linux Wine component check verified the application's Windows administrator-role query, root instance named pipe, service registration, configuration loading and the graceful WPF restart status used by the companion. The packaged main application's complete startup and live UI remain part of Mac acceptance.

To reproduce that suite with a configured Wine runtime, set `WINEPREFIX` and run `Platforms/YAAGL/replay-tests.sh /absolute/new/test-build /absolute/path/to/wine` from the checkout. It builds a dedicated xUnit host and uses upstream tests, assertions and skip rules.

Wine output goes to `~/Library/Logs/BetterGI for YAAGL/wine.log`. BetterGI's own logs are in the Windows payload's log directory. If discovery fails, check the game title, the selected region/prefix, and whether another BetterGI instance is open. If only capture fails, recheck the companion's Screen Recording permission and the selected capture mode. After restarting the game, exit and reopen the companion to select the new native window.

## Rebuild

Use macOS 15 or later on Apple Silicon with Xcode Command Line Tools, .NET SDK 10.0.404, Node.js 22, npm, Python 3 and Git. Run from the BetterGI checkout. Use a new output directory for each build.

```sh
out="$PWD/out/BetterGI for YAAGL"
Platforms/YAAGL/build-payload.sh "$out"
Platforms/YAAGL/build-host.sh "$out"
cp Platforms/YAAGL/README.md "$out/README.md"
ditto -c -k --keepParent "$out" "$PWD/out/BetterGI-YAAGL-arm64.zip"
```

The payload script builds both executables, resolves the asset NuGets specified in the project and builds the two web views from pinned Git revisions and npm lockfiles. The native host links only system frameworks. Set `SIGN_IDENTITY` to a local signing identity to replace the default ad-hoc signature. The **BetterGI for YAAGL** Actions workflow builds the archive on Apple Silicon and Intel macOS runners, uploads an ARM64 build from each, then tests with the checksum-pinned Wine and DXMT distributions from YAAGL. Runner access to Screen Recording is reported separately. For upstream merges, check the capture factory and Win32 client geometry, the YAAGL loader/prefix conventions, and rerun the fixture.
