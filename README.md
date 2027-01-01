# RCEasyControl 1.7.11

RCEasyControl 是一款国产 Windows 桌面助手。说出应用名和要做的事，或者打一句话，它会找到窗口，定位控件，执行操作，再读取结果。你可以在同一个面板给不同窗口安排任务，随时改口或单独停下一项。

在 Edge 和 Chrome 中遇到图形人机验证时，助手可按画面依次点选物体、拖动滑块并确认，通过后继续原任务。需要支持图像输入的模型及窗口画面操作权限；成功率取决于模型和网站。

[安装版](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.11/RCEasyControl-1.7.11-windows-x64-setup.exe) · [便携版](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.11/RCEasyControl-1.7.11-windows-x64-portable.zip) · [宣传片](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.1/RCEasyControl-1.3.1.mp4) · [SHA-256 校验](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.11/SHA256SUMS.txt) · [发布页](https://github.com/RulerCor/RCEasyControl/releases/tag/v1.7.11)

[English](#english) · [使用指南](docs/guide.md) · [安装与维护](setup/README.md) · [历史源码构建](https://github.com/RulerCor/RCEasyControl/blob/v1.5.2/docs/build.md) · [历史版本实测](https://github.com/RulerCor/RCEasyControl/blob/v1.5.2/docs/performance.md) · [MCP](docs/mcp.md) · [RC Graphics 接口](docs/rcg-api.md)

![RCEasyControl 产品介绍](assets/cover.jpg)

## 第一次使用

支持 Windows 10 2004 及以上或 Windows 11，均需 x64 和 .NET Framework 4.8。安装包未做 Authenticode 签名，请从发布页下载并对照校验文件。便携版完整解压后运行 `RCEasyControl.exe`。

1. 打开 **连接模型**，选择服务商和模型。需要密钥时填入 API 密钥，可用当前 Windows 账户加密保存。也能先点 **试试离线示例**，看它在练习窗口填写、点击和核对查询结果。
2. 打开一个可编辑文档。点 **说话**，说「在当前文档里输入下周一下午两点开会」。也可以打字按 **Enter**。默认跟随当前应用，点名文档或应用就能换目标。
3. 继续说「不对，改成下午三点」，或者要求它「指给我看」。说「停」会停止后续操作，麦克风保持开启。说「结束对话」会关闭这次会话和收音。

按 **F9** 打开快捷输入。点标题栏的齿轮切换 **深色外观**。任务开始时，主面板可收至屏幕顶部，保留当前动作、回执和停止入口。任务结束或中断时，面板回到原位。收音时整条常驻栏随输入强弱变化。需要补充信息时，可以在栏内回答、点击选项或输入文字。Windows 11 22H2 及以上在系统允许时使用原生 Acrylic 毛玻璃。关闭透明效果或使用高对比度时使用实底。

## 一个面板，多个窗口

打开周报草稿和素材清单，先让它「在周报草稿里整理本周进展」，处理期间再输入「后台整理素材清单，标出片尾素材」。每一项都能展开查看原要求、状态和回执。点行内 **停止** 只停这一项。点 **全部停止** 或快速连按两次 **Esc** 可紧急中断。已经发出的操作仍可能生效。

- **前台优先**。没有特别说明时优先在前台操作。明确说「后台」时，程序只尝试可用的后台路径。最多同时处理六项，模型请求和不同窗口的观察可以并行。同一窗口依次处理，真正需要前台焦点的动作轮流进行。
- **看得见的操作**。虚拟指针标出落点，填写时描出输入框，拖动时给出起点和终点。浮条区分准备、已发出和回读。任务回读表示程序重新读取了窗口，业务是否成功要看实际结果。
- **按页面操作**。在 Chrome 中优先使用当前页面的搜索框、菜单和可见结果。控件信息不足时，可根据选定窗口的画面定位。遇到阻碍会先重新查看，连同初次尝试最多走三种路线。仍无法继续时，常驻栏会说明原因。
- **前台接管提示**。屏幕边框表示正在执行一段已授权的前台操作。边框出现时，普通键鼠输入会暂时被拦截，避免误触。快速连按两次 **Esc** 可停止控制并恢复键鼠。
- **说话和打字可以交替使用**。选择支持实时音频的官方服务时，在同一按钮下接入 Gemini 4 Live 或 OpenAI `gpt-realtime-2.1`。服务不可用时退回本机转写，所选文字模型继续处理。浮条标明收音和音频去向。在 **设置 → 语音输入** 可选 **仅在本机转写**。
- **连接一次，随时切换**。点输入框下方的模型名切换服务商、模型或速度，未提交的草稿会保留。在 **设置 → 系统代理** 只勾选需要跟随 Windows 代理的服务商。支持自定义兼容接口和局域网端口。HTTP 会明文传输内容和密钥。
- **按需看画面**。优先通过 Windows 控件接口读取和操作。需要图像时由 RC Capture 读取窗口，支持通过 RC Graphics 加速图像采集、缩放和读回。
- **接入其他客户端**。通过 MCP 提供窗口观察与操作工具。按 **Ctrl + K** 查找功能，或点输入框旁的 **＋** 打开浮窗、听写草稿和更多操作。

所选服务可能收到任务、转写文字和必要的窗口内容，包括控件、画面与识别文字。开启实时音频时，音频会发给对应服务。服务可用性、免费额度和费用取决于账户、地区和服务商。重要操作可先用 **指给我看** 或 **只看下一步**。请避开敏感内容。受保护窗口、权限差异、自绘控件和应用自身的限制可能影响操作。

**设置 → 详细日志** 提供英文诊断记录，可复制或导出。**上传诊断日志** 默认关闭，开启后仅发送新产生的诊断事件，以及应用版本、系统和硬件概要与随机安装标识。上传不包含任务内容、窗口标题、截图、音频、文件路径或凭证。 [日志与诊断说明](docs/guide.md#详细日志)

既有公开版本的权利见 [MITNC 1.0 非商业许可](LICENSE)。图标、插画及第三方组件的权利范围见 [许可和声明](THIRD-PARTY-NOTICES.txt)。

## English

RCEasyControl is a Windows desktop assistant for voice and text. Name an app and say what you want to do. It locates the window, uses accessible controls or an image when needed, and reads the result back. The interface supports English and Simplified Chinese.

For graphical human verification in Edge and Chrome, the assistant can select objects in order, drag sliders, confirm, and continue the original task. This requires an image-capable model and permission to operate the window image; success depends on the model and website.

[Installer](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.11/RCEasyControl-1.7.11-windows-x64-setup.exe) · [Portable ZIP](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.11/RCEasyControl-1.7.11-windows-x64-portable.zip) · [Product video](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.1/RCEasyControl-1.3.1.mp4) · [Checksums](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.11/SHA256SUMS.txt)

1. Use x64 Windows 10 version 2004 or later, or Windows 11 x64, with .NET Framework 4.8. The installer is unsigned. Check the published SHA-256 before opening it. For portable use, extract the entire archive.
2. Choose a provider and model in **Connect a model**, or try the offline practice window. Click the model name below the input to switch saved profiles. Proxy settings are per provider under **Settings → System proxy**.
3. Type a request and press **Enter**, or select **Speak** for ongoing voice interaction. The bar shows where audio goes. Eligible Google and OpenAI connections can use live audio. Local transcription sends text to your selected task model. Model services may charge for requests and receive relevant window contents.
4. Manage up to six tasks in one panel. Foreground actions take turns. Explicitly ask for background work on supported windows. Stop a row independently or press **Esc** twice in quick succession to cancel pending work. Already dispatched actions may still take effect.

The main panel can move to the top of the screen when a task starts and return when the task finishes or stops. The same panel shows progress, action results, and questions. The whole bar responds to microphone input. Answer by voice, choose an option, or type. Press **F9** for a compact composer, or use the gear icon to switch to **Dark appearance**. The floating composer, listening bar, and replies use Windows Acrylic when available and fall back to a solid color.

In Chrome, the assistant prefers the current page's search fields, menus, and visible results. It can use the selected window's image when controls provide too little information. When blocked, it takes another look and can take up to three routes including the original attempt before reporting why it paused. A screen border marks brief, authorized foreground control. Ordinary mouse and keyboard input is temporarily blocked during that action. Press **Esc** twice in quick succession to interrupt control and restore input.

**Settings → Detailed logs** shows English diagnostics that you can copy or export. **Upload diagnostic logs** is off by default. If enabled, it sends only new diagnostic events along with the app version, basic system and hardware information, and a randomly generated installation ID. Uploads exclude task content, window titles, screenshots, audio, file paths, and credentials. [Diagnostics and privacy](docs/guide.md#english)

Both downloads include RC Graphics acceleration and support fallback to standard Windows capture. See [MITNC 1.0](LICENSE) for the terms of previously published source versions and the [notices](THIRD-PARTY-NOTICES.txt) for third-party terms.

[Building the v1.5.2 source](https://github.com/RulerCor/RCEasyControl/blob/v1.5.2/docs/build.md#prerequisites) · [Earlier performance measurements](https://github.com/RulerCor/RCEasyControl/blob/v1.5.2/docs/performance.md#reading-the-results) · [MCP](docs/mcp.md) · [RCG API](docs/rcg-api.md) · [SDK](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.1/RCG-API-v2-1.3.1-sdk.zip)
