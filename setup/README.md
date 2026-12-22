# RCEasyControl 1.3.1 安装与维护

[下载安装包](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.1/RCEasyControl-1.3.1-windows-x64-setup.exe) · [下载校验](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.1/SHA256SUMS.txt) · [发布页](https://github.com/RulerCor/RCEasyControl/releases/tag/v1.3.1)

## 安装

适用于 Windows 10 2004 或更新版本及 Windows 11，均为 x64，需要 .NET Framework 4.8。

1. 下载同版安装包和 `SHA256SUMS.txt`。可在下载目录打开 PowerShell，运行下方命令并对照清单中的安装包一行。
2. 双击安装包，点 **安装**。程序安装到当前账户的 `%LOCALAPPDATA%\Programs\RCEasyControl`，无需管理员权限。想要桌面图标，可展开 **快捷方式与安装位置**，勾选 **创建桌面快捷方式**。
3. 从开始菜单打开 **RCEasyControl**。首次打开 **连接模型** 时，可以点 **试试离线示例**。 [使用指南](../docs/guide.md)

```powershell
Get-FileHash -LiteralPath .\RCEasyControl-1.3.1-windows-x64-setup.exe -Algorithm SHA256
```

## 更新、修复和卸载

- **更新**。打开 **设置 → 软件更新**，检查 GitHub 稳定版。应用验证清单签名和安装包大小、SHA-256。先结束任务、讲解和收音并关闭其他任务窗和浮窗，再点 **更新并重新打开**。已保存的设置可继续使用。未保存的草稿和临时密钥会在重启后清除。
- **手动更新**。退出程序，结束使用该副本的 MCP 会话，运行经校验的新版安装包并点 **更新**。
- **修复与回滚**。运行同版本安装包，点 **修复**。更新保留一份上一版程序。要恢复时，退出应用，打开安装包并选 **回滚至** 后面显示的版本。更新、修复和回滚会沿用现有的桌面快捷方式选项。
- **卸载**。先停止共享、移除此副本的客户端连接并退出应用。可从 Windows 的应用列表卸载，也可运行安装目录中的 `RCEasyControl-Uninstall.exe`。卸载会清理受管程序文件、快捷方式、卸载登记和回滚副本。设置、任务和增强语音包仍可从 `%LOCALAPPDATA%\RCEasyControl` 读取。
- **安装或更新失败**。文件被占用时，关闭应用、正在使用该副本的客户端与其他安装窗口，再试一次。遇到路径冲突时，检查报错所指的目录。卸载程序完整路径最长 252 个字符。

## 从源码构建

使用 Visual Studio 2022 或 Build Tools 2022 的 MSBuild、Roslyn 和 .NET Framework 4.8。先构建 x64 应用，再从源码根目录打包。载荷目录至少包含同版 `RCEasyControl.exe` 和 `RCEasyControl.Capture.dll`。分发时一并提供 `THIRD-PARTY-NOTICES.txt`。若附带可选图形模块，使用与本版校验值匹配的二进制。将输出放在载荷目录外。 [构建指南](../docs/build.md) · [RCG API](../docs/rcg-api.md)

```powershell
.\setup\build.ps1 -Payload .\bin -OutFile .\dist\RCEasyControl-1.3.1-windows-x64-setup.exe -Version 1.3.1
```

可用 `-WorkDirectory` 指定构建临时目录。安装器测试可通过 `setup/test.ps1` 在独立工作目录运行。
