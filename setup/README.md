# RCEasyControl 1.7.12 安装与维护

[下载安装包](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.12/RCEasyControl-1.7.12-windows-x64-setup.exe) · [下载校验](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.12/SHA256SUMS.txt) · [发布页](https://github.com/RulerCor/RCEasyControl/releases/tag/v1.7.12) · [English](#english)

## 安装

适用于 Windows 10 2004 或更新版本及 Windows 11，均为 x64，需要 .NET Framework 4.8。

1. 下载同版安装包和 `SHA256SUMS.txt`。可在下载目录打开 PowerShell，运行下方命令并对照清单中的安装包一行。
2. 双击安装包，点 **安装**。程序安装到当前账户的 `%LOCALAPPDATA%\Programs\RCEasyControl`，无需管理员权限。想要桌面图标，可展开 **快捷方式与安装位置**，勾选 **创建桌面快捷方式**。
3. 从开始菜单打开 **RCEasyControl**。首次打开 **连接模型** 时，可以点 **试试离线示例**。 [使用指南](../docs/guide.md)

```powershell
Get-FileHash -LiteralPath .\RCEasyControl-1.7.12-windows-x64-setup.exe -Algorithm SHA256
```

任务开始时，主面板可收至屏幕顶部，显示进度、回执和需要补充的问题。结束或中断后，面板回到原位。出现前台接管边框时，快速连按两次 **Esc** 可停止控制并恢复键鼠。 [执行与停止](../docs/guide.md#执行与停止)

在 **设置 → 详细日志** 可查看、复制或导出英文日志。**上传诊断日志** 默认关闭，可在同一页核对当前设置和发送的数据范围。 [详细日志](../docs/guide.md#详细日志)

## 更新、修复和卸载

- **更新**。打开 **设置 → 软件更新**，检查 GitHub 稳定版。应用验证清单签名和安装包大小、SHA-256。点击 **更新并重新打开** 后，安装器会强制关闭同一安装目录下的所有 RCEasyControl 窗口、MCP 和语音后台进程，完成更新后重新打开。已保存的设置可继续使用，请先保存草稿；未保存内容和临时密钥会在重启后清除。
- **手动更新**。运行经校验的新版安装包并点 **更新**，安装器会自动关闭此安装的运行进程。若旧版应用内更新仍显示“此安装正在使用”，请直接下载并运行新版安装包。其他目录的便携副本保持运行。
- **修复与回滚**。运行同版本安装包，点 **修复**。更新保留一份上一版程序。要恢复时，退出应用，打开安装包并选 **回滚至** 后面显示的版本。更新、修复和回滚会沿用现有的桌面快捷方式选项。
- **卸载**。先停止共享、移除此副本的客户端连接并退出应用。可从 Windows 的应用列表卸载，也可运行安装目录中的 `RCEasyControl-Uninstall.exe`。卸载会清理受管程序文件、快捷方式、卸载登记和回滚副本。设置、任务和增强语音包仍可从 `%LOCALAPPDATA%\RCEasyControl` 读取。
- **安装或更新失败**。如果自动关闭后仍提示文件被占用，请关闭其他安装窗口或占用文件的外部程序，再试一次。遇到路径冲突时，检查报错所指的目录。卸载程序完整路径最长 252 个字符。

## 构建历史版本

公开源码的构建与打包请查看 [v1.5.2 安装器文档](https://github.com/RulerCor/RCEasyControl/blob/v1.5.2/setup/README.md)。

## English

Setup requires Windows 10 version 2004 or later or Windows 11, x64, and .NET Framework 4.8. Verify the download against the matching `SHA256SUMS.txt`, then run Setup and select **Install**. Setup installs for the current Windows user without requiring administrator rights. Launch **RCEasyControl** from the Start menu. [Installer](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.12/RCEasyControl-1.7.12-windows-x64-setup.exe) · [Checksums](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.12/SHA256SUMS.txt)

The panel can move to the top of the screen to show progress and questions during a task. It returns when the task finishes or stops. If a screen border appears during foreground control, press **Esc** twice in quick succession to stop control and restore input. **Settings → Detailed logs** provides English diagnostics. **Upload diagnostic logs** is off by default. [User guide](../docs/guide.md#english) · [Diagnostic data](../docs/guide.md#detailed-logs-and-diagnostic-uploads)

To update, open **Settings → Software updates** and select **Update and reopen**. Setup forcibly closes every RCEasyControl window, MCP server, and speech worker from that installation, then reopens the app. Save drafts first; saved settings are retained. Copies in other directories are left running. If an older app still blocks the update because the installation is in use, download and run the new installer directly. The matching installer offers repair and rollback options when available. Uninstall from Windows' app list. Your saved tasks and settings are retained. [Portable edition](../docs/portable.md#english)
