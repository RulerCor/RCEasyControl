# RCEasyControl v1.3.4

修复操作范围判断。说「勾选只看直达」时，应用会把「只看直达」识别为复选框名称，继续执行同一条指令中的填写和查询。明确要求只查看时，应用仍会拦截修改。

[安装版](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.4/RCEasyControl-1.3.4-windows-x64-setup.exe) · [便携版](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.4/RCEasyControl-1.3.4-windows-x64-portable.zip) · [SHA-256](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.4/SHA256SUMS.txt)

适用于 Windows 10 2004 及以上或 Windows 11 x64，需要 .NET Framework 4.8。已安装的应用可从 **设置 → 软件更新** 获取。安装包未做 Authenticode 签名，应用内更新验证单独签名的更新清单和安装包摘要。

## English

Checkbox labels such as `只看直达` (direct trips only) no longer cause a request to check the box to be treated as read-only. Explicit read-only requests still block changes.
