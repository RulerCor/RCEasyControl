# RCEasyControl v1.7.12

## 简体中文

- 安装、更新和修复时，安装器会强制关闭同一安装目录下的 RCEasyControl 主程序、MCP 和语音后台进程，继续替换程序文件。其他目录的副本保持运行。
- 应用内更新不再因其他实例占用而提前拦截。完成下载、签名和文件摘要核验后，由安装器处理进程关闭并重新打开应用。
- 已保存的设置、任务和语音包会保留，请先保存草稿。若旧版仍显示“此安装正在使用”，直接下载并运行本版安装包即可。
- 保留 v1.7.11 的图形人机验证自动处理能力。安装包未做 Authenticode 签名，请核对 SHA-256；应用内更新验证签名清单。

支持 Windows 10 2004 或更新版本以及 Windows 11 x64，需要 .NET Framework 4.8。

## English

- Installation, updates, and repair now forcibly close the main app, MCP servers, and speech workers from the same installation directory before replacing files. Copies in other directories stay running.
- In-app updates no longer stop early because another instance is running. After download, signature, and file-hash checks, Setup closes the processes and reopens the app.
- Saved settings, tasks, and speech packs are retained. Save drafts first. If an older app still says the installation is in use, download and run this installer directly.
- Includes the automatic graphical verification capability from v1.7.11. The installer has no Authenticode signature; verify its SHA-256. In-app updates verify the signed manifest.

Requires Windows 10 version 2004 or later or Windows 11 x64, with .NET Framework 4.8.

[安装版 / Installer](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.12/RCEasyControl-1.7.12-windows-x64-setup.exe) · [便携版 / Portable ZIP](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.12/RCEasyControl-1.7.12-windows-x64-portable.zip) · [SHA-256](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.12/SHA256SUMS.txt)
