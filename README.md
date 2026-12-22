# RCEasyControl 1.1.0

用一句话请 RCEasyControl 帮你操作 Windows 窗口。可以查找内容、填写搜索框，也可以问一个按钮在哪里。支持后台操作的控件能在鼠标留在原处时完成任务。

[安装版](https://github.com/RulerCor/RCEasyControl/releases/download/v1.1.0/RCEasyControl-1.1.0-windows-x64-setup.exe) · [便携版](https://github.com/RulerCor/RCEasyControl/releases/download/v1.1.0/RCEasyControl-1.1.0-windows-x64-portable.zip) · [演示视频](https://github.com/RulerCor/RCEasyControl/releases/download/v1.1.0/RCEasyControl-1.1.0.mp4) · [下载校验](https://github.com/RulerCor/RCEasyControl/releases/download/v1.1.0/SHA256SUMS.txt) · [发布页](https://github.com/RulerCor/RCEasyControl/releases/tag/v1.1.0)

[English](#english) · [构建与测试](docs/build.md) · [响应速度与资源占用](docs/performance.md)

![RCEasyControl](assets/cover.jpg)

## 试试第一句话

适用于 64 位（x64）的 Windows 10 2004 或更新版本及 Windows 11，需要 .NET Framework 4.8。安装后从开始菜单打开。使用便携版时，完整解压后运行 `RCEasyControl.exe`。

1. 首次打开 **连接模型** 时，可点 **试试离线示例**，看它在本机完成一次查询。做日常任务时，在这里选服务和模型，之后可从 **+ → 模型** 改选。
2. 打开想操作的应用。在主界面输入「在当前窗口的搜索框输入杭州，再点搜索」，按 **Enter** 或点发送箭头。也可以按住 **F8** 说一句再松开。直接说出应用名也行，例如「在记事本里输入上海」。
3. 第一次需要读取窗口时，确认是你想操作的窗口，再点 **允许并开始**。平时先用窗口的控件，任务需要时会按已确认的范围查看该窗口。画面上的点击等操作会另行确认。

点输入框旁的 **+** 展开工具栏。可从 **固定应用** 手动选窗，也可以用 **听写** 先转成草稿，或打开 **浮窗**。点 **说话** 可开启持续对话。说「停止」可以打断本轮，说「结束对话」可以关闭会话和收音。

**切换模型**。在 **+ → 模型** 点选已保存的连接。点 **添加或编辑模型** 可以切换服务商、添加其他模型或设置速度。同一模型的不同速度档可分别保存。切换不会提交任务，输入框里的草稿会保留。

任务文字会发给所选模型。共享前请避开含密码、验证码或其他私密内容的窗口。停止会取消后续操作，已经发出的动作仍可能生效。

[使用指南](docs/guide.md) · [安装与维护](setup/README.md) · [便携版说明](docs/portable.md) · [本版说明](RELEASE.md) · [MCP 接入](docs/mcp.md) · [RCG API](docs/rcg-api.md)

## English

RCEasyControl helps you work in Windows apps by voice or text. Ask where a control is or ask the app to fill in a search field and run a query. Supported controls can respond in the background while you use the pointer elsewhere.

[Installer](https://github.com/RulerCor/RCEasyControl/releases/download/v1.1.0/RCEasyControl-1.1.0-windows-x64-setup.exe) · [Portable ZIP](https://github.com/RulerCor/RCEasyControl/releases/download/v1.1.0/RCEasyControl-1.1.0-windows-x64-portable.zip) · [Demo with optional English subtitles](https://github.com/RulerCor/RCEasyControl/releases/download/v1.1.0/RCEasyControl-1.1.0.mp4) · [SHA-256 checksums](https://github.com/RulerCor/RCEasyControl/releases/download/v1.1.0/SHA256SUMS.txt)

You need x64 Windows 10 version 2004 or later, or Windows 11 x64, with .NET Framework 4.8. The Windows installer is unsigned. Check the file against the published checksums. For the portable edition, extract the whole ZIP and run `RCEasyControl.exe`. The interface is in Chinese.

1. Choose **试试离线示例** to try a search in a practice window. For everyday tasks, select a provider and model under **连接模型**. Enter a key if the service requires one.
2. Open the app you want to use. Name it in your request or let RCEasyControl follow the active app. Press **Enter** to send. Hold **F8** in an empty input box to speak once. Use **说话** for an ongoing conversation. The **+** button opens more tools.
3. Check the selected window and provider before allowing access. Task text goes to your chosen model. With permission, the app reads controls and can request an image of that window when needed. Keep sensitive information out of shared windows. Some actions require further confirmation. **停止任务** cancels pending steps. Actions already sent may still take effect.

Under **+ → 模型**, select a saved model to switch providers without losing your draft. Choose **添加或编辑模型** to add a provider, another model or a speed preset. Credentials saved on this device are encrypted for the current Windows account.

[Build and test](docs/build.md#prerequisites) · [Performance](docs/performance.md#reading-the-results) · [MCP](docs/mcp.md) · [RCG API](docs/rcg-api.md)
