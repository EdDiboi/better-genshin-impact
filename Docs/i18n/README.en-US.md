# BetterGI for YAAGL on Apple Silicon

[简体中文](../../README.md) | English

This fork runs BetterGI alongside Genshin Impact on Apple Silicon Macs. **BetterGI for YAAGL.app** opens on its own, without the game. Once the game window appears, the companion starts capture automatically, captures the game through macOS ScreenCaptureKit and runs BetterGI in the same Wine environment for image recognition, scripts, and keyboard and mouse input.

**[Download the Mac package](https://github.com/EdDiboi/better-genshin-impact/releases/latest)** · [Detailed installation guide](../../Platforms/YAAGL/README.md#installation) · [Compatibility](../../Platforms/YAAGL/README.md#verification-and-limits)

## Install and launch

1. On an **Apple Silicon Mac running macOS 15 or later**, install YAAGL and Rosetta. Select **Wine 11.0 DXMT (signed, with patches)** in YAAGL, then start Genshin Impact and enter the game. [Get YAAGL](https://github.com/yaagl/yet-another-anime-game-launcher)
2. Download `BetterGI-YAAGL-arm64.zip` from the latest release linked above and unzip it. No GitHub account is needed. Place the extracted folder somewhere writable, such as `~/Applications/`, and keep the app beside its `BetterGI` folder.
3. Open **BetterGI for YAAGL.app** and BetterGI opens right away. Start the game through YAAGL whenever you like and leave its window on your primary display. YAAGL waits for every Wine program to exit when it starts or closes the game, so BetterGI saves its settings and closes briefly, then reopens and starts capture once the game window appears. Grant access in **System Settings → Privacy & Security → Screen & System Audio Recording**. Quit and reopen the app if macOS asks. The first time BetterGI brings the game to the front, macOS asks whether it may control “System Events”. Choose Allow.
4. On BetterGI’s Home page, select **macOS ScreenCaptureKit**, then open **Test Image Capture** and select the game window. Check that the mini-map and HUD edges in the preview line up with the game. Return focus to the game before starting a task.

## Update BetterGI

YAAGL updates the launcher and game. To update BetterGI, click **检查更新** (Check for updates) in BetterGI’s **设置** (Settings); BetterGI also checks at startup. After you confirm, BetterGI closes, the companion downloads the new package, replaces the program files and reopens BetterGI. Settings, task groups, scripts and records in the `User`, `Data`, `Plugins`, `Repos` and `log` folders stay as they are, and the Screen Recording permission is kept. [Updating and syncing upstream](../../Platforms/YAAGL/README.md#update-bettergi-on-your-mac)

## Credits and license

Thanks to the upstream BetterGI contributors. This fork adds the Mac companion and packaging under the GNU General Public License, version 3. [Upstream BetterGI](https://github.com/babalae/better-genshin-impact) · [GPLv3 license](../../LICENSE) · [Modification notice and acknowledgments](../../Platforms/YAAGL/NOTICE.md) · [BetterGI FAQ](https://www.bettergi.com/faq.html)
