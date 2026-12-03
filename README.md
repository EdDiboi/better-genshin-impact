# BetterGI for Apple Silicon Macs

This fork runs BetterGI alongside Genshin Impact on an Apple Silicon Mac. Launch the game through YAAGL, then open **BetterGI for YAAGL.app**. The companion captures the game window with macOS ScreenCaptureKit and runs BetterGI in the same Wine environment, where it can recognize text and objects, run scripts, and send keyboard and mouse input.

**[Download the Mac build](https://github.com/EdDiboi/better-genshin-impact/actions/workflows/yaagl-macos.yml?query=branch%3Arefactor%2F20260930)** · [Installation and troubleshooting](Platforms/YAAGL/README.md#installation) · [Update an existing installation](Platforms/YAAGL/README.md#update-bettergi-on-your-mac)

## Install and launch

1. On an **Apple Silicon Mac running macOS 15 or later**, set up YAAGL and Rosetta. In YAAGL, select **Wine 11.0 DXMT (signed, with patches)**, the runtime tested with this fork. Launch Genshin and confirm you can reach a playable scene. [Get YAAGL](https://github.com/yaagl/yet-another-anime-game-launcher)
2. Sign in to GitHub and open a successful run from the Mac build link above. Under **Artifacts**, download **BetterGI-YAAGL-arm64-macos-latest**. Unzip the download, then unzip the `BetterGI-YAAGL-arm64.zip` inside. Move the extracted folder somewhere writable, such as `~/Applications/`. Keep the app and the adjacent `BetterGI` folder together.
3. Leave the game window visible on your primary display and open **BetterGI for YAAGL.app**. Grant it access in **System Settings → Privacy & Security → Screen & System Audio Recording**. Reopen the companion if macOS asks.
4. On BetterGI’s Home page, select **macOS ScreenCaptureKit** and open **Test Image Capture**. Select the game window. Check that the mini-map and the edges of the HUD line up with the preview, then return focus to the game before starting a task.

## What has been tested?

On hosted Apple Silicon Macs running macOS 15 and 26, the packaged app captured a Direct3D test window, sent a key and a targeted click, and showed fresh pixels in BetterGI’s preview after moving and resizing the window. CPU text recognition, object detection, JavaScript execution, and importing and exporting routes in the browser editor also passed. Each Mac passed 705 upstream gameplay and script replay tests, with nine upstream skips. [Mac test results](https://github.com/EdDiboi/better-genshin-impact/actions/runs/47026492717)

Live pickups, dialogue, combat and route following still need verification in a logged-in game on a physical Mac. Start with a nearby pickup or a short dialogue before trying a longer route. The guide also covers physical Retina displays, global hotkeys, overlays and embedded web views. [Feature compatibility](Platforms/YAAGL/README.md#verification-and-limits) · [In-game checks](Platforms/YAAGL/README.md#verify-the-game-on-your-mac)

Upstream BetterGI’s FAQ discusses the account risks of using third-party automation in Genshin Impact. [BetterGI FAQ](https://www.bettergi.com/faq.html)

## Updates

YAAGL handles its own launcher and game updates. To update BetterGI, quit the companion, back up `BetterGI/User`, and extract a new Mac build alongside the old one. Copy your settings, scripts and routes into the new package. Keep the previous folder until you’ve checked the preview and a familiar task. [Update guide](Platforms/YAAGL/README.md#update-bettergi-on-your-mac)

## Credits and license

BetterGI and its automation features come from the upstream BetterGI contributors. EdDiboi maintains this fork’s Mac companion and packaging. BetterGI is distributed under the GNU General Public License, version 3. [Upstream BetterGI](https://github.com/babalae/better-genshin-impact) · [GPLv3 license](LICENSE) · [Fork notice and acknowledgments](Platforms/YAAGL/NOTICE.md)
