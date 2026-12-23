# RCEasyControl v1.3.5

修复本机设置保存。已有主设置和最近备份可读取时，较早的备份被占用或设为只读也可以切换模型和保存设置。应用会在详细日志中标记暂缓的备份，并在后续保存时继续轮换。

[安装版](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.5/RCEasyControl-1.3.5-windows-x64-setup.exe) · [便携版](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.5/RCEasyControl-1.3.5-windows-x64-portable.zip) · [SHA-256](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.5/SHA256SUMS.txt)

适用于 Windows 10 2004 及以上或 Windows 11 x64，需要 .NET Framework 4.8。已安装的应用可从 **设置 → 软件更新** 获取。安装包未做 Authenticode 签名，应用内更新验证单独签名的更新清单和安装包摘要。

## English

Fixes saving settings and switching models when the older settings backup is locked or read-only and the primary and most recent backup remain readable. The diagnostic log records the deferred rotation.
