# RCEasyControl v1.1.0

[GitHub 发布页](https://github.com/RulerCor/RCEasyControl/releases/tag/v1.1.0)

## 本版内容

- **打开就能说出要求**。主界面用输入框、发送箭头和 **说话** 键开始任务。打字或按住 **F8** 说一句，直接说应用名，或让程序跟随当前应用。多个同名窗口可用名字或序号区分。**+** 工具栏可打开模型、语音、固定应用、听写、并行任务、浮窗和更多工具。
- **在多个服务和模型间切换**。**+ → 模型** 显示已保存的模型，点一下即可切换。点 **添加或编辑模型** 增加连接。不同模型和速度档单独保存。切换后保留草稿，换模型后重新确认读窗。未保存密钥的服务会在需要时请你补填。
- **先读控件，按需看画面**。第一次读取窗口时核对范围并确认，无需预选权限。普通文字后台任务在相同范围内可接着做，授权持续 3 分钟，可一键撤回。明确要求的安全常规查询可直接执行，其他更改需要确认。任务有需要时会按授权读取窗口画面和文字。明确询问图表、颜色或图片时，模型也可以直接请求画面。
- **持续对话**。点 **说话** 可开启一段独立的语音会话。顶部浮条可静音、打字、查看进度和停止。说「停止」只打断本轮任务，说「结束对话」关闭会话和麦克风。
- **本机工具和对外接入**。可离线练习、预览窗口和识别文字。MCP 共享前会带出当前窗口，核对后允许按需读取，操作单独确认。桌面讲解、实时协作和 MCP 各自确认共享范围。RCG API v2 SDK 提供 Windows x64 单窗采集接口和示例。应用仅加载与本版匹配的可选图形模块，标准采集可独立运行。 [RCG API](https://github.com/RulerCor/RCEasyControl/blob/v1.1.0/docs/rcg-api.md)
- **稳定版更新**。从 **设置 → 软件更新** 检查 GitHub 发布。应用验证发布清单签名，下载后核对安装包大小与 SHA-256。安装版可确认更新并重新打开。便携版从发布页下载新版 ZIP，也可在更新页打开经校验的安装包。

## 下载

适用于 Windows 10 2004 或更新版本及 Windows 11，均为 x64，需要 .NET Framework 4.8。安装包未做 Windows 代码签名。下载后请用同版清单核对文件的 SHA-256。从 1.0.0 升级请下载本版安装包，之后安装版可在应用中更新。

| 用途 | 下载 |
| --- | --- |
| 安装到当前 Windows 账户 | [RCEasyControl-1.1.0-windows-x64-setup.exe](https://github.com/RulerCor/RCEasyControl/releases/download/v1.1.0/RCEasyControl-1.1.0-windows-x64-setup.exe) |
| 完整解压后直接运行 | [RCEasyControl-1.1.0-windows-x64-portable.zip](https://github.com/RulerCor/RCEasyControl/releases/download/v1.1.0/RCEasyControl-1.1.0-windows-x64-portable.zip) |
| 演示视频 | [RCEasyControl-1.1.0.mp4](https://github.com/RulerCor/RCEasyControl/releases/download/v1.1.0/RCEasyControl-1.1.0.mp4) |
| 采集接口 SDK | [RCG-API-v2-1.1.0-sdk.zip](https://github.com/RulerCor/RCEasyControl/releases/download/v1.1.0/RCG-API-v2-1.1.0-sdk.zip) |
| 文件校验清单 | [SHA256SUMS.txt](https://github.com/RulerCor/RCEasyControl/releases/download/v1.1.0/SHA256SUMS.txt) |
| 应用更新清单 | [RCEasyControl-update-v1.txt](https://github.com/RulerCor/RCEasyControl/releases/download/v1.1.0/RCEasyControl-update-v1.txt) |

[使用指南](https://github.com/RulerCor/RCEasyControl/blob/v1.1.0/docs/guide.md) · [安装与维护](https://github.com/RulerCor/RCEasyControl/blob/v1.1.0/setup/README.md) · [便携版说明](https://github.com/RulerCor/RCEasyControl/blob/v1.1.0/docs/portable.md) · [MCP 接入](https://github.com/RulerCor/RCEasyControl/blob/v1.1.0/docs/mcp.md)
