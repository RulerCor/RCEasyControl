# RCEasyControl 1.7.13 便携版

[便携版 ZIP](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.13/RCEasyControl-1.7.13-windows-x64-portable.zip) · [下载校验](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.13/SHA256SUMS.txt) · [发布页](https://github.com/RulerCor/RCEasyControl/releases/tag/v1.7.13) · [English](#english)

## 解压和打开

适用于 Windows 10 2004 或更新版本及 Windows 11，均为 x64，需要 .NET Framework 4.8。

1. 下载 ZIP 后，可在下载目录打开 PowerShell，运行下方命令。输出结果应与同版 `SHA256SUMS.txt` 中便携版对应的一行相同。
2. 右键 ZIP，点 **全部解压缩**。打开解压后的文件夹，双击 `RCEasyControl.exe`。请把同版的 `RCEasyControl.Capture.dll` 和随包文件留在同一目录。
3. 初次打开可点 **试试离线示例**。连接模型后，打字或点 **说话** 直接提交要求。需要代理时，先在 **设置 → 系统代理** 勾选服务商。 [使用指南](guide.md)

```powershell
Get-FileHash -LiteralPath .\RCEasyControl-1.7.13-windows-x64-portable.zip -Algorithm SHA256
```

任务开始时，主面板可收至屏幕顶部。进度、回执和问题都在这里显示，结束或中断后面板会回到原位。出现屏幕边框时，程序正在短时接管前台输入。快速连按两次 **Esc** 可停止控制并恢复键鼠。 [执行与停止](guide.md#执行与停止)

## 更新、移动和移除

- 便携版默认关闭自动检查。在 **设置 → 软件更新** 可点 **检查更新**，也可开启 **自动检查 GitHub 稳定版**。继续用便携版时，下载并校验新版 ZIP，退出旧版后完整解压到新目录。
- **下载并打开安装包** 会核对安装包，再打开当前用户安装程序。以后可从开始菜单启动已安装的版本。 [安装与维护](../setup/README.md)
- 同一 Windows 账户下，安装版和便携版共用 `%LOCALAPPDATA%\RCEasyControl` 中的设置、任务和增强语音包。移动程序文件夹时，本机仍从这里读取。用 Windows 加密的密钥绑定当前账户。点击输入框下方的模型名可切换已保存的连接，点 **添加或编辑模型** 可以增加服务、模型和速度档。
- **设置 → 详细日志** 可查看或导出英文日志。**上传诊断日志** 默认关闭，使用已有设置的账户可在此核对上传开关。 [详细日志](guide.md#详细日志)
- 移动或删除解压目录前，请结束任务、收音和 MCP 共享，移除指向该副本的客户端连接，再退出 RCEasyControl。 [MCP 接入指南](mcp.md)

## English

The portable edition requires Windows 10 version 2004 or later or Windows 11, x64, and .NET Framework 4.8. Verify the ZIP against the matching `SHA256SUMS.txt`, extract the whole archive, and run `RCEasyControl.exe` from the extracted folder. Keep the bundled files together. [Portable ZIP](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.13/RCEasyControl-1.7.13-windows-x64-portable.zip) · [Checksums](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.13/SHA256SUMS.txt)

The main panel can move to the top of the screen during a task to show progress, results, and questions. It returns when the task finishes or stops. If a screen border marks foreground control, press **Esc** twice in quick succession to interrupt and restore mouse and keyboard input. [Using the task panel](guide.md#english)

For a portable update, close the old copy, then verify and extract the new ZIP to a new folder. Portable and installed copies share settings on the same Windows account. To view or export English logs, open **Settings → Detailed logs**. **Upload diagnostic logs** is off by default. You can check the current setting there if the account already has a profile. [Diagnostic data](guide.md#detailed-logs-and-diagnostic-uploads)
