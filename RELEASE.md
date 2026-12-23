# RCEasyControl v1.3.6

- 切换模型时先提交加密的主设置。即使两份备份都被占用或设为只读，也能保存切换结果。详细日志会分别记录暂缓轮换的备份。
- 安装和升级会刷新桌面、开始菜单以及指向当前安装程序的任务栏固定图标，统一使用现有的 Mon3tr 图标。

[安装版](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.6/RCEasyControl-1.3.6-windows-x64-setup.exe) · [便携版](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.6/RCEasyControl-1.3.6-windows-x64-portable.zip) · [SHA-256](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.6/SHA256SUMS.txt)

适用于 Windows 10 2004 及以上或 Windows 11 x64，需要 .NET Framework 4.8。已安装的应用可从 **设置 → 软件更新** 获取。安装包未做 Authenticode 签名，应用内更新验证单独签名的更新清单和安装包摘要。

## English

- Commits encrypted primary settings before refreshing recovery copies. Locked or read-only recovery copies can be refreshed on a later save.
- Refreshes the desktop, Start menu and matching taskbar pin icons when installing or upgrading.
