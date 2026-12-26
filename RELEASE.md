# RCEasyControl v1.6.2

## 简体中文

- **改善麦克风断流后的恢复。** Windows 听写保留设备返回的原始错误。增强语音在采集失败后会立即中断解码，避免把残余语音提交为新指令。
- **页面变化后继续任务。** 控件编号随 Chrome 地址栏建议变化时，应用会核对控件身份。原目标确实变了，会重新读取当前窗口，再从已完成的步骤往下做。截图可用时也会交给模型判断。Chrome 的附属弹窗按所属窗口归类，默认浏览器提示挡住任务时可以选择「稍后设置」。
- **在屏幕顶部回答问题。** 需要选择应用或补充任务信息时，顶部常驻条会显示问题。可以用语音回答，也可以点击选项或输入回复。
- **详细诊断统一使用英文。** 面板、复制和文本导出包含收音后端、设备阶段、重试耗时、Windows 错误码和模型回复校验阶段。

支持 Windows 10 2004 或更新版本及 Windows 11 x64，需要 .NET Framework 4.8。应用内更新核验签名清单和安装包。手动下载时可对照 SHA-256。

## English

- **Recover more reliably when microphone data stops.** Windows speech recognition preserves the original device error. Enhanced speech cancels decoding when capture fails, preventing a partial utterance from becoming a new command.
- **Continue after the page changes.** The app verifies control identity when Chrome address-bar suggestions renumber controls. If the target actually changes, the app rechecks the same window and resumes from completed progress, using a fresh screenshot when available. Owned Chrome pop-ups are grouped with their main window, and a blocking default-browser prompt can be deferred.
- **Answer questions from the bar at the top of the screen.** The bar offers voice and text replies and clickable choices when the app needs a window selection or a clarification.
- **Read detailed diagnostics in English.** The viewer, clipboard and text export show the speech backend, device stages, retry timing, Windows error codes and the phase of model reply validation.

Requires Windows 10 version 2004 or later or Windows 11, x64, with .NET Framework 4.8. In-app updates verify the signed manifest and installer. Use the published SHA-256 checksums for manual downloads.

[安装版 / Installer](https://github.com/RulerCor/RCEasyControl/releases/download/v1.6.2/RCEasyControl-1.6.2-windows-x64-setup.exe) · [便携版 / Portable ZIP](https://github.com/RulerCor/RCEasyControl/releases/download/v1.6.2/RCEasyControl-1.6.2-windows-x64-portable.zip) · [SHA-256](https://github.com/RulerCor/RCEasyControl/releases/download/v1.6.2/SHA256SUMS.txt)
