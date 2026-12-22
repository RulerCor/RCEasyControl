# RCEasyControl v1.3.0

在同一个面板里说话、打字，给几个不同的窗口安排不同的事。你可以对着周报说「整理本周进展」，再补一句「另外，后台核对素材清单」。浮条显示它正在听什么、准备做什么。想停下一项，点对应任务旁的 **停止** 就行。

## 这次改了什么

- **说话只用一个按钮**。点 **说话** 开始持续对话。支持的官方模型连接可以使用 Gemini 4 Live 或 OpenAI `gpt-realtime-2.1`，沿用当前供应商的系统代理选择。听到应用名时可以预先查找窗口，意图明确后再动手。实时连接失败时改用本机识别，再把文字交给已选模型。浮条显示 **本机转写** 或正在接收音频的服务。麦克风临时不可用时可以继续打字。
- **改口优先**。新发音会先在本机暂停待发动作。「停」中断当前操作并保留对话。「结束对话」关闭收音。单项停止、全部停止和静音分别生效。程序不能撤回已经发出的动作。
- **最多六项并行**。在任务运行时直接输入下一项，或按 **Ctrl + N** 回到任务区。同一个窗口依次处理，不同窗口可同时等待模型或观察界面。默认前台优先，明确说「后台」时限定为后台路径。需要前台焦点的操作轮流进行。
- **操作过程看得见**。主界面改用深色背景与青绿色晶体。常驻收音条、协作浮窗和回复使用半透明玻璃效果。指针、输入框描边、拖动轨迹和窗口边角随实际动作更新，发出操作和读回结果分别显示。支持减少动态效果、系统高对比度和透明效果回退。
- **更容易找到目标**。改善中文口语名称匹配、同名窗口选择、任务栏和通知区域图标定位。可在明确请求下尝试打开受支持的应用或还原唯一匹配的窗口。混合进程窗口仅使用可核实的控件，避免将无权读取的画面发给模型。
- **设置更简单**。在输入框上方点模型名即可换服务和速度档。首次连接可直接选 **仅本次使用**。语音模型按活跃度和内存自动释放。设置子页按返回键回到上一级，保留草稿。保存失败时可以保留原配置继续试用。**设置 → 详细日志** 支持筛选异常、复制、导出和清空，不记录密钥、任务原文、声音或画面。

## 下载和更新

| 用途 | 文件 |
| --- | --- |
| 安装到当前 Windows 账户 | [RCEasyControl-1.3.0-windows-x64-setup.exe](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.0/RCEasyControl-1.3.0-windows-x64-setup.exe) |
| 便携版，完整解压后运行 | [RCEasyControl-1.3.0-windows-x64-portable.zip](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.0/RCEasyControl-1.3.0-windows-x64-portable.zip) |
| 《国产开源也能Dive——RCEasyControl》操作示意 | [RCEasyControl-1.3.0.mp4](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.0/RCEasyControl-1.3.0.mp4) |
| RCG API v2 开发包 | [RCG-API-v2-1.3.0-sdk.zip](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.0/RCG-API-v2-1.3.0-sdk.zip) |
| 文件校验清单 | [SHA256SUMS.txt](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.0/SHA256SUMS.txt) |
| 应用自动更新清单 | [RCEasyControl-update-v1.txt](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.0/RCEasyControl-update-v1.txt) |

适用于 Windows 10 2004 及以上或 Windows 11 x64，需要 .NET Framework 4.8。安装版可从 **设置 → 软件更新** 获取更新。安装包未做 Authenticode 签名，应用内更新使用单独签名的发布清单并校验 SHA-256。便携版请下载完整压缩包。两个版本均自带 RCG，兼容性检查失败时可回退到标准采集。

模型服务可能收到任务内容、转写文字和需要读取的窗口内容。实时音频服务可能收费，能否使用及免费额度由供应商决定。在 **设置 → 语音输入** 可选择仅在本机转写。请避开敏感窗口。

主程序源码以 [MITNC 1.0 非商业许可](https://github.com/RulerCor/RCEasyControl/blob/v1.3.0/LICENSE) 公开。商业使用需要单独授权，RCG 加速引擎闭源。本次沿用上一版图形引擎。[许可和声明](https://github.com/RulerCor/RCEasyControl/blob/v1.3.0/THIRD-PARTY-NOTICES.txt)

[使用指南](https://github.com/RulerCor/RCEasyControl/blob/v1.3.0/docs/guide.md) · [安装与维护](https://github.com/RulerCor/RCEasyControl/blob/v1.3.0/setup/README.md) · [便携版说明](https://github.com/RulerCor/RCEasyControl/blob/v1.3.0/docs/portable.md) · [MCP](https://github.com/RulerCor/RCEasyControl/blob/v1.3.0/docs/mcp.md) · [采集实测](https://github.com/RulerCor/RCEasyControl/blob/v1.3.0/docs/performance.md) · [RCG API](https://github.com/RulerCor/RCEasyControl/blob/v1.3.0/docs/rcg-api.md)

## English

RCEasyControl 1.3.0 brings ongoing voice input, typing and up to six tasks into one Windows panel. Actions prefer the foreground unless you ask for background execution. Work targeting the same window is serialized. Each task has its own status, stop button and receipt. A separate indicator distinguishes action delivery from reading the window back.

Eligible Google and OpenAI connections support live audio, with local transcription as a fallback. The bar shows the active audio route. Stop interrupts pending actions locally. Actions already sent may still take effect. Provider charges and availability vary. The release also improves application matching, model switching, settings navigation and local diagnostics.

Use x64 Windows 10 version 2004 or later, or Windows 11 x64, with .NET Framework 4.8. Both packages include the proprietary RCG engine and support standard capture fallback. The installer is unsigned. In-app updates verify a separately signed manifest and the installer hash. Original application code is available under MITNC 1.0 for non-commercial use.
