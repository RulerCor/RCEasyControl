# RCEasyControl v1.2.0

[GitHub 发布页](https://github.com/RulerCor/RCEasyControl/releases/tag/v1.2.0)

RCEasyControl 是一款 Windows 桌面助手。说一句话或打一行字，它就能找到目标应用、完成操作，再把结果告诉你。它优先通过 Windows 控件接口在后台操作，遇到图表或自绘界面时，再用自研 RCG API 获取窗口画面，交给模型识别。支持后台操作的应用即使被其他窗口挡住也能继续工作，你可以照常使用鼠标和键盘，还能让多个窗口并行处理任务。

## 这次更新了什么

- **说完就做**　主界面提交的文字或普通语音任务直接开始。按应用名或当前窗口定位目标，同名时可用序号澄清。需要自己操作时可以让助手指给你看。
- **持续对话**　点一次 **说话** 开始本机收音。可以随时改口、静音或切换到打字。说「停止」打断本轮，说「结束对话」关闭收音。用量限制移到 **语音输入 → 更多语音设置**，默认不限请求次数。
- **按服务商设置代理**　在 **设置 → 系统代理** 逐项选择需要跟随 Windows 代理的服务商，其余直连。首次连接模型时展开 **更多选项** 也可以设置。获取模型、文字和语音判断、任务执行及匹配的实时服务共用该选择。修复部分 .NET 环境下的 HTTPS 握手失败。
- **局域网服务**　自定义模型支持 HTTP 或 HTTPS 地址、端口和 `/v1` 前缀。HTTP 会明文传输密钥及内容，请仅在可信网络使用。
- **RCG API**　安装包与便携包均带图形加速。优化 4K 到 1440 像素长边的缩放和双平面读回。设备或能力不可用时，应用自动尝试兼容的同窗路径，保留原有的窗口身份、内容保护和取消检查。

[查看本版窗口采集实测](https://github.com/RulerCor/RCEasyControl/blob/v1.2.0/docs/performance.md) · [RCG API 开发指南](https://github.com/RulerCor/RCEasyControl/blob/v1.2.0/docs/rcg-api.md)

## 使用前请留意

任务和转写文字会发给选定的模型，需要时还包括目标窗口的控件、画面、识别文字和操作摘要。云端服务可能计费。请避开敏感内容，重要任务可先用 **只看下一步**。停止能取消后续步骤，无法撤回已经送达的操作。MCP 共享、主动共享屏幕及实时音频直传仍由各入口控制。

## 下载

适用于 Windows 10 2004 或更新版本及 Windows 11，均为 x64，需要 .NET Framework 4.8。安装包未做 Windows 代码签名。下载后请用同版清单核对文件的 SHA-256。1.1.0 安装版可在 **设置 → 软件更新** 获取此版本。更早的版本请下载安装包。

| 用途 | 下载 |
| --- | --- |
| 安装到当前 Windows 账户 | [RCEasyControl-1.2.0-windows-x64-setup.exe](https://github.com/RulerCor/RCEasyControl/releases/download/v1.2.0/RCEasyControl-1.2.0-windows-x64-setup.exe) |
| 完整解压后直接运行 | [RCEasyControl-1.2.0-windows-x64-portable.zip](https://github.com/RulerCor/RCEasyControl/releases/download/v1.2.0/RCEasyControl-1.2.0-windows-x64-portable.zip) |
| 42 秒功能介绍（动画示意） | [RCEasyControl-1.2.0.mp4](https://github.com/RulerCor/RCEasyControl/releases/download/v1.2.0/RCEasyControl-1.2.0.mp4) |
| 采集接口 SDK | [RCG-API-v2-1.2.0-sdk.zip](https://github.com/RulerCor/RCEasyControl/releases/download/v1.2.0/RCG-API-v2-1.2.0-sdk.zip) |
| 文件校验清单 | [SHA256SUMS.txt](https://github.com/RulerCor/RCEasyControl/releases/download/v1.2.0/SHA256SUMS.txt) |
| 应用更新清单 | [RCEasyControl-update-v1.txt](https://github.com/RulerCor/RCEasyControl/releases/download/v1.2.0/RCEasyControl-update-v1.txt) |

[使用指南](https://github.com/RulerCor/RCEasyControl/blob/v1.2.0/docs/guide.md) · [安装与维护](https://github.com/RulerCor/RCEasyControl/blob/v1.2.0/setup/README.md) · [便携版说明](https://github.com/RulerCor/RCEasyControl/blob/v1.2.0/docs/portable.md) · [MCP 接入](https://github.com/RulerCor/RCEasyControl/blob/v1.2.0/docs/mcp.md)
