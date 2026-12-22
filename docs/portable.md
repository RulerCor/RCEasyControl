# RCEasyControl 1.2.0 便携版

[便携版 ZIP](https://github.com/RulerCor/RCEasyControl/releases/download/v1.2.0/RCEasyControl-1.2.0-windows-x64-portable.zip) · [下载校验](https://github.com/RulerCor/RCEasyControl/releases/download/v1.2.0/SHA256SUMS.txt) · [发布页](https://github.com/RulerCor/RCEasyControl/releases/tag/v1.2.0)

## 解压和打开

适用于 Windows 10 2004 或更新版本及 Windows 11，均为 x64，需要 .NET Framework 4.8。

1. 下载 ZIP 后，可在下载目录打开 PowerShell，运行下方命令。输出结果应与同版 `SHA256SUMS.txt` 中便携版对应的一行相同。
2. 右键 ZIP，点 **全部解压缩**。打开解压后的文件夹，双击 `RCEasyControl.exe`。请把同版的 `RCEasyControl.Capture.dll` 和随包文件留在同一目录。
3. 初次打开可点 **试试离线示例**。连接模型后，打字或点 **说话** 直接提交要求。需要代理时，先在 **设置 → 系统代理** 勾选服务商。 [使用指南](https://github.com/RulerCor/RCEasyControl/blob/v1.2.0/docs/guide.md)

```powershell
Get-FileHash -LiteralPath .\RCEasyControl-1.2.0-windows-x64-portable.zip -Algorithm SHA256
```

`RCEasyControl.Capture.dll` 提供标准采集。官方便携包内含 RCG API 的 `RCEasyControl.Graphics.dll`。程序只加载通过本版校验的文件，加载失败时自动使用标准采集。要换版本，请用完整的新包。 [RCG API](https://github.com/RulerCor/RCEasyControl/blob/v1.2.0/docs/rcg-api.md)

## 更新、移动和移除

- 便携版默认关闭自动检查。在 **设置 → 软件更新** 可点 **检查更新**，也可开启 **自动检查 GitHub 稳定版**。继续用便携版时，下载并校验新版 ZIP，退出旧版后完整解压到新目录。
- **下载并打开安装包** 会核对安装包，再打开当前用户安装程序。以后可从开始菜单启动已安装的版本。 [安装与维护](https://github.com/RulerCor/RCEasyControl/blob/v1.2.0/setup/README.md)
- 同一 Windows 账户下，安装版和便携版共用 `%LOCALAPPDATA%\RCEasyControl` 中的设置、任务和增强语音包。移动程序文件夹时，本机仍从这里读取。用 Windows 加密的密钥绑定当前账户。可从 **+ → 模型** 切换已保存的连接，点 **添加或编辑模型** 可以增加服务、模型和速度档。
- 移动或删除解压目录前，请结束任务、收音和 MCP 共享，移除指向该副本的客户端连接，再退出 RCEasyControl。 [MCP 接入指南](https://github.com/RulerCor/RCEasyControl/blob/v1.2.0/docs/mcp.md)
