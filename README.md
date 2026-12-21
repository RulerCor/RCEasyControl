# RCEasyControl

让选中的 Windows 窗口在后台填写、点击并核对结果。你可以继续用鼠标做自己的事。

Run tasks in a selected Windows window while you keep using your mouse. Dictate a draft, review the actions and verify the result.

[安装包 / Setup](https://github.com/RulerCor/RCEasyControl/releases/download/v1.0.0/RCEasyControl-1.0.0-windows-x64-setup.exe)　[便携版 / Portable](https://github.com/RulerCor/RCEasyControl/releases/download/v1.0.0/RCEasyControl-1.0.0-windows-x64-portable.zip)　[演示 / Video](https://github.com/RulerCor/RCEasyControl/releases/download/v1.0.0/RCEasyControl-1.0.0-demo-1080p60.mp4)　[SHA-256](https://github.com/RulerCor/RCEasyControl/releases/download/v1.0.0/SHA256SUMS.txt)

[![RCEasyControl for Windows x64 · 按住说话，松开核对](assets/cover.jpg)](https://github.com/RulerCor/RCEasyControl/releases/download/v1.0.0/RCEasyControl-1.0.0-demo-1080p60.mp4)

[简体中文](#第一次使用) · [English](#quick-start) · [使用指南 / Guide](docs/guide.md) · [MCP](docs/mcp.md) · [性能与测试 / Benchmarks](docs/performance.md) · [构建 / Build](docs/build.md)

## 第一次使用

适用于 **Windows 10 2004 或更高版本、Windows 11 x64**，需要 .NET Framework 4.8。界面使用简体中文。首发文件未签名，请从本仓库的 [Releases](https://github.com/RulerCor/RCEasyControl/releases) 下载并核对 SHA-256。

1. 运行安装包，或把便携包完整解压后打开 `RCEasyControl.exe`。点击 **试跑离线示例**，会打开独立的行程查询练习窗，实际填写「上海」、点击「查询」，并读回「已查询 上海」。全程无需模型、麦克风或网络。
2. 留着练习窗，选中编辑框里的示例文字。按住 **F8** 说「在目的地输入杭州，然后点击查询，然后等待出现已查询杭州」。松开看草稿。想用中英混合听写，可到 **设置 → 在线安装**，也能从两个官方原包离线导入。
3. 保留 **仅演练**，按 **Ctrl + Enter** 检查。取消勾选后再按一次，核对弹窗里的目标和操作，允许后执行。**连按两次 Esc** 停止后续步骤。已投递的动作可能继续生效。

| 想做的事 | 操作 |
| --- | --- |
| 找窗口、任务或设置 | 按 Ctrl + K，或拖动准星选窗。Ctrl + R 读取控件 |
| 复用任务 | Ctrl + S 保存。重新载入会切回演练 |
| 同时处理多个窗口 | Ctrl + N 新建任务，最多 6 个。同一实例内对同一目标的任务排队 |
| 识别自绘界面 | 按需开启「附带画面」「文字识别」「画面操作」，每个坐标动作单独核对 |
| 接入 Codex | 点击 **接入 Codex → 检查接入状态 → 连接此副本**，重启 Codex 后在本机选窗和授权 |

目标可以被遮挡，请保持窗口打开且未最小化。默认「仅后台操作」只向支持的控件或窗口投递操作，不移动系统鼠标。应用自身可能弹窗。如果应用切到前台，请检查结果。取消「仅后台操作」会允许可能改变焦点的 Windows 辅助功能。密码、受保护内容、权限差异及部分自绘控件会限制操作。请勿共享敏感页面。

主程序、安装器、标准采集模块和测试源码在本仓库公开。发行包附可选的闭源图形加速模块。用 `RCEASYCONTROL_CAPTURE=standard` 启动或从源码构建，都可以使用标准采集路径。增强语音由用户选择安装，音频只在本机识别。使用外部模型或 MCP 时，请核对将发送的文字、控件和画面。

## Quick start

Use **Windows 10 version 2004 or later, or Windows 11, x64** with .NET Framework 4.8. The interface is in Simplified Chinese. Download the unsigned release from [Releases](https://github.com/RulerCor/RCEasyControl/releases) and check the published SHA-256 digest.

1. Run Setup or extract the entire portable ZIP and start `RCEasyControl.exe`. Select **试跑离线示例** to open a separate practice window. It fills in Shanghai, clicks Search and checks the result offline. No model or microphone is required.
2. Select the sample draft. Hold **F8** to dictate a replacement or edit it directly. To enable local Chinese and English dictation, open **设置 → 在线安装** or use the two original archives described in the [guide](docs/guide.md#english).
3. Keep **仅演练** checked and press **Ctrl + Enter** to rehearse. Uncheck it and run again to review the actions and grant permission. **Press Esc twice** to stop further steps. Delivered actions can still take effect.

Press **Ctrl + K** to find a window, task or setting, **Ctrl + R** to read controls, **Ctrl + S** to save a task and **Ctrl + N** to open another task. Up to six tasks can work on separate windows. Tasks aimed at the same window queue within the app instance. For Codex, select **接入 Codex → 检查接入状态 → 连接此副本**. See the [connection guide](docs/mcp.md#client-guide).

Keep the target open and restored. Overlapping windows are fine on supported apps. Background mode sends targeted actions without moving the system pointer. A target app can still open a dialog. Allowing accessibility actions can change focus. Password fields, protected content, privilege differences and some custom controls limit what can run. Check what your MCP client or chosen model service will receive.

This repository publishes the application, installer, standard capture module and tests. Release packages include an optional closed-source graphics module. Standard capture works without it. Enhanced voice is an optional upstream download. Speech recognition runs locally.

© RulerCor
