# RCEasyControl 1.2.0

RCEasyControl 是一款 Windows 桌面助手。说一句话或打一行字，它就能找到目标应用、完成操作，再把结果告诉你。它优先通过 Windows 控件接口在后台操作，遇到图表或自绘界面时，再用自研 RCG API 获取窗口画面，交给模型识别。支持后台操作的应用即使被其他窗口挡住也能继续工作，你可以照常使用鼠标和键盘，还能让多个窗口并行处理任务。

[安装版](https://github.com/RulerCor/RCEasyControl/releases/download/v1.2.0/RCEasyControl-1.2.0-windows-x64-setup.exe) · [便携版](https://github.com/RulerCor/RCEasyControl/releases/download/v1.2.0/RCEasyControl-1.2.0-windows-x64-portable.zip) · [42 秒功能介绍](https://github.com/RulerCor/RCEasyControl/releases/download/v1.2.0/RCEasyControl-1.2.0.mp4) · [下载校验](https://github.com/RulerCor/RCEasyControl/releases/download/v1.2.0/SHA256SUMS.txt) · [发布页](https://github.com/RulerCor/RCEasyControl/releases/tag/v1.2.0)

[English](#english) · [构建与测试](docs/build.md) · [响应速度与资源占用](docs/performance.md)

![RCEasyControl](assets/cover.jpg)

## 试试第一句话

适用于 64 位（x64）的 Windows 10 2004 或更新版本及 Windows 11，需要 .NET Framework 4.8。安装后从开始菜单打开。使用便携版时，完整解压后运行 `RCEasyControl.exe`。

1. 首次打开 **连接模型** 时，可点 **试试离线示例**，看它在本机完成一次查询。做日常任务时，在这里选服务和模型，之后可从 **+ → 模型** 改选。
2. 打开想操作的应用。在主界面输入「在当前窗口的搜索框输入杭州，再点搜索」，按 **Enter** 或点发送箭头。也可以按住 **F8** 说一句再松开。直接说出应用名也行，例如「在记事本里输入上海」。
3. 任务会直接开始。说出应用名或文档名即可，遇到同名窗口时，可以说「第二个」。只想找位置，可以说「指给我看」。

点输入框旁的 **+** 展开工具栏。可从 **固定应用** 手动选窗，也可以用 **听写** 先转成草稿，或打开 **浮窗**。点 **说话** 可开启持续对话。说「停止」可以打断本轮，说「结束对话」可以关闭会话和收音。

**切换模型**。在 **+ → 模型** 点选已保存的连接。点 **添加或编辑模型** 可以切换服务商、添加其他模型或设置速度。同一模型的不同速度档可分别保存。切换不会提交任务，输入框里的草稿会保留。

**按服务商选择代理**。在 **设置 → 系统代理** 勾选需要跟随 Windows 网络设置的服务商，其余模型继续直连。添加模型时也可先展开 **更多选项** 选择代理，再点 **获取模型**。自定义接口支持局域网地址和端口。[连接指南](docs/guide.md#系统代理)

任务、语音转写和必要的窗口控件、画面及识别文字会发给所选模型。请避开敏感内容。云端服务可能计费。HTTP 会明文传输，请只在可信网络使用。停止会取消后续操作，已经发出的动作仍可能生效。

[使用指南](docs/guide.md) · [安装与维护](setup/README.md) · [便携版说明](docs/portable.md) · [本版说明](RELEASE.md) · [MCP 接入](docs/mcp.md) · [RCG API](docs/rcg-api.md)

## English

RCEasyControl helps you work in Windows apps by voice or text. Ask where a control is or ask the app to fill in a search field and run a query. Supported controls can respond in the background while you use the pointer elsewhere.

[Installer](https://github.com/RulerCor/RCEasyControl/releases/download/v1.2.0/RCEasyControl-1.2.0-windows-x64-setup.exe) · [Portable ZIP](https://github.com/RulerCor/RCEasyControl/releases/download/v1.2.0/RCEasyControl-1.2.0-windows-x64-portable.zip) · [Product overview](https://github.com/RulerCor/RCEasyControl/releases/download/v1.2.0/RCEasyControl-1.2.0.mp4) · [SHA-256 checksums](https://github.com/RulerCor/RCEasyControl/releases/download/v1.2.0/SHA256SUMS.txt)

You need x64 Windows 10 version 2004 or later, or Windows 11 x64, with .NET Framework 4.8. The Windows installer is unsigned. Check the file against the published checksums. For the portable edition, extract the whole ZIP and run `RCEasyControl.exe`. The interface is in Chinese.

1. Choose **试试离线示例** to try a search in a practice window. For everyday tasks, select a provider and model under **连接模型**. Enter a key if the service requires one.
2. Open the app you want to use. Name it in your request or let RCEasyControl follow the active app. Press **Enter** to send. Hold **F8** in an empty input box to speak once. Use **说话** for an ongoing conversation. The **+** button opens more tools.
3. Submitted text and ordinary voice tasks start immediately. The model receives the request, speech transcripts and relevant window contents, including images and recognized text when needed. Avoid sensitive windows. Stop cancels pending steps. Actions already sent may still take effect.

Under **+ → 模型**, select a saved model to switch providers without losing your draft. Choose **添加或编辑模型** to add a provider, another model or a speed preset. Credentials saved on this device are encrypted for the current Windows account.

Under **设置 → 系统代理**, select individual providers to follow the Windows proxy and bypass rules. Other model providers connect directly. For a new provider, open **更多选项** to set the route before fetching models. Custom HTTP and HTTPS endpoints support LAN hosts and ports. Plain HTTP exposes credentials and content to the network.

[Build and test](docs/build.md#prerequisites) · [Performance](docs/performance.md#reading-the-results) · [MCP](docs/mcp.md) · [RCG API](docs/rcg-api.md)
