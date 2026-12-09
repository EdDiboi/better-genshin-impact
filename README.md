# BetterGI for YAAGL · Apple 芯片 Mac 版

简体中文 | [English](Docs/i18n/README.en-US.md)

这个分支让你在搭载 Apple 芯片的 Mac 上，通过 YAAGL 在《原神》中使用 BetterGI（更好的原神）。**BetterGI for YAAGL.app** 可以在游戏启动前打开。它会等待游戏窗口出现，再通过 macOS 的 ScreenCaptureKit 捕获游戏画面，并在同一个 Wine 环境中运行 BetterGI，以识别画面、执行脚本和发送键鼠操作。

**[下载 Mac 安装包](https://github.com/EdDiboi/better-genshin-impact/actions/workflows/yaagl-macos.yml?query=branch%3Arefactor%2F20260930)** · [详细安装指南（英文）](Platforms/YAAGL/README.md#installation) · [兼容性说明（英文）](Platforms/YAAGL/README.md#verification-and-limits)

## 安装与启动

1. 在运行 **macOS 15 或更高版本**的 Apple 芯片 Mac 上安装 YAAGL 和 Rosetta。在 YAAGL 中选择 **Wine 11.0 DXMT (signed, with patches)**，启动《原神》并进入游戏。 [获取 YAAGL](https://github.com/yaagl/yet-another-anime-game-launcher)
2. 登录 GitHub，打开上方链接中的一次成功构建，在 **Artifacts** 中下载 **BetterGI-YAAGL-arm64-macos-latest**。先解压下载的文件，再解压里面的 `BetterGI-YAAGL-arm64.zip`。把解压出的文件夹放到可写位置，例如 `~/Applications/`，并将应用与旁边的 `BetterGI` 文件夹放在一起。
3. 打开 **BetterGI for YAAGL.app**。如果游戏尚未启动，请用 YAAGL 启动游戏，并将游戏窗口留在主显示器上。游戏窗口出现后，BetterGI 会自动启动。在 **系统设置 → 隐私与安全性 → 屏幕与系统音频录制**中授权。如 macOS 提示重新打开应用，请退出后再打开。
4. 在 BetterGI 的启动页选择 **macOS ScreenCaptureKit**，打开 **测试图像捕获** 并选择游戏窗口。确认预览里的小地图和界面边缘与游戏画面对齐，再切回游戏开始任务。

## 更新 BetterGI

YAAGL 负责更新启动器和游戏。更新 BetterGI 时，先退出应用并备份旧安装包中的 `BetterGI/User`，再将新安装包解压到另一个文件夹。把备份中的设置、脚本和路线复制到新安装包的 `BetterGI/User`。确认截图预览和常用任务正常后，再移除旧安装包。 [更新及同步上游指南（英文）](Platforms/YAAGL/README.md#update-bettergi-on-your-mac)

## 致谢与许可

感谢 BetterGI 原项目的贡献者。这个分支添加了 Mac 配套应用和安装包，采用 GNU 通用公共许可证第 3 版。 [BetterGI 原项目](https://github.com/babalae/better-genshin-impact) · [GPLv3 许可证](LICENSE) · [修改声明与致谢](Platforms/YAAGL/NOTICE.md) · [BetterGI 常见问题](https://www.bettergi.com/faq.html)
