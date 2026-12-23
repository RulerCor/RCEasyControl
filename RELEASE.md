# RCEasyControl v1.3.3

修复 OpenAI 实时语音的连接兼容问题。使用官方 OpenAI 服务时，应用可在会话确认后开始收音和识别意图。持续对话浮条仍会显示音频去向。连接不可用时，应用会切换到本机转写。

[安装版](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.3/RCEasyControl-1.3.3-windows-x64-setup.exe) · [便携版](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.3/RCEasyControl-1.3.3-windows-x64-portable.zip) · [SHA-256](https://github.com/RulerCor/RCEasyControl/releases/download/v1.3.3/SHA256SUMS.txt)

适用于 Windows 10 2004 及以上或 Windows 11 x64，需要 .NET Framework 4.8。已安装的应用可从 **设置 → 软件更新** 获取。安装包未做 Authenticode 签名，应用内更新验证单独签名的更新清单和安装包摘要。

## English

Fixes an OpenAI Realtime session compatibility issue that caused a premature fallback to local transcription. The listening bar displays the active audio destination. Local transcription remains available when the live connection fails.
