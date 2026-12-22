# RCEasyControl v1.3.1

说出要操作的应用和任务，或直接打字。默认在前台操作，需要后台时说一句「在后台」即可。一个面板可以同时安排最多六项任务。按 **F9** 打开协作浮窗，随时改口或叫停。

## 这次改了什么

- **第一次看窗口更快。** RCG 同时准备图形设备和窗口。多个任务同时开始时可以共用这次准备工作。在同一台测试机上，新进程首次读取预览的 P95 从 245.51 降到 186.79 毫秒。
- **部分表单能更早返回预览。** 符合条件的无边框 Windows Forms 窗口可直接重绘和缩放。遇到缺块、超时、标题栏或超出范围时，自动使用同一窗口的系统采集。无需开关或手动选图形后端。
- **保留细节。** 点击前的精确核对、选区原图和连续观察照旧取图。传给模型的 JPEG 复用临时空间，编码质量保持不变。
- **切回来时更安静。** 回到主界面，原来按钮上的提示不再自行弹出。按 Tab 重新选中按钮时仍显示说明。

在 Windows 11、Radeon 780M、系统报告 17 Hz 的环境中，用 1920 × 1080 的自建无边框表单测量从检查目标到生成预览 JPEG 的耗时。只取预览时，P50 / P95 从 67.50 / 95.57 降到 34.02 / 41.35 毫秒。保留原图时，P50 从 63.46 增至 66.53 毫秒，P95 基本不变。其他类型和尺寸的窗口结果各异。上述数据不含网络和模型推理。

## 下载和更新

| 用途 | 文件 |
| --- | --- |
| 安装到当前 Windows 账户 | [RCEasyControl-1.3.1-windows-x64-setup.exe](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.1/RCEasyControl-1.3.1-windows-x64-setup.exe) |
| 便携版，完整解压后运行 | [RCEasyControl-1.3.1-windows-x64-portable.zip](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.1/RCEasyControl-1.3.1-windows-x64-portable.zip) |
| 《国产开源也能Dive——RCEasyControl》操作示意 | [RCEasyControl-1.3.1.mp4](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.1/RCEasyControl-1.3.1.mp4) |
| RCG API v2 开发包 | [RCG-API-v2-1.3.1-sdk.zip](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.1/RCG-API-v2-1.3.1-sdk.zip) |
| 文件校验清单 | [SHA256SUMS.txt](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.1/SHA256SUMS.txt) |
| 应用自动更新清单 | [RCEasyControl-update-v1.txt](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.1/RCEasyControl-update-v1.txt) |

适用于 Windows 10 2004 及以上或 Windows 11 x64，需要 .NET Framework 4.8。安装版可从 **设置 → 软件更新** 获取更新。安装包未做 Authenticode 签名，应用内更新使用单独签名的发布清单并校验 SHA-256。便携版请下载完整压缩包。两个版本均自带 RCG，兼容性检查失败时可回退到标准采集。

模型服务可能收到任务内容、转写文字和需要读取的窗口内容。实时音频服务可能收费，能否使用及免费额度由供应商决定。在 **设置 → 语音输入** 可选择仅在本机转写。请避开敏感窗口。

主程序源码以 [MITNC 1.0 非商业许可](https://github.com/RulerCor/RCEasyControl/blob/v1.3.1/LICENSE) 公开。商业使用需要单独授权，RCG 加速引擎闭源。[许可和声明](https://github.com/RulerCor/RCEasyControl/blob/v1.3.1/THIRD-PARTY-NOTICES.txt)

[使用指南](https://github.com/RulerCor/RCEasyControl/blob/v1.3.1/docs/guide.md) · [安装与维护](https://github.com/RulerCor/RCEasyControl/blob/v1.3.1/setup/README.md) · [便携版说明](https://github.com/RulerCor/RCEasyControl/blob/v1.3.1/docs/portable.md) · [MCP](https://github.com/RulerCor/RCEasyControl/blob/v1.3.1/docs/mcp.md) · [采集实测](https://github.com/RulerCor/RCEasyControl/blob/v1.3.1/docs/performance.md) · [RCG API](https://github.com/RulerCor/RCEasyControl/blob/v1.3.1/docs/rcg-api.md)

## English

RCEasyControl 1.3.1 prepares the graphics device and window in parallel on the first read. Eligible borderless Windows Forms windows can return a scaled preview directly. Incomplete repaints and unsupported layouts fall back to Windows capture of the same window. No configuration changes are needed. Original pixel checks and JPEG quality are preserved. Returning to the panel no longer reopens the previous button hint.

In a 17 Hz Windows 11 test session on a Radeon 780M, preview-only P50 for one synthetic 1080p form fell from 67.50 to 34.02 ms. Retaining the original frame raised P50 from 63.46 to 66.53 ms. Network and inference times are excluded. See the [full measurements](https://github.com/RulerCor/RCEasyControl/blob/v1.3.1/docs/performance.md#reading-the-results).

Use x64 Windows 10 version 2004 or later, or Windows 11 x64, with .NET Framework 4.8. Both packages include the proprietary RCG engine and standard capture fallback. The installer is unsigned. In-app updates verify a separately signed manifest and the installer hash. The main application code is available under MITNC 1.0 for non-commercial use.
