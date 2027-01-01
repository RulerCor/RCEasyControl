# RCEasyControl v1.7.13

## 简体中文

- Windows 拒绝切换前台时，助手会尝试当前窗口中可直接执行的后台控件。没有这类入口时，任务暂停并提示先选中目标窗口。
- 画面操作在输入发送前被拦截时，详细日志会区分窗口位置变化、遮挡、截图复检失败和落点像素变化。助手根据原因重新读取控件或画面。
- 在真实 Edge 中验证了仅凭画面点击、滚动和打开列表项的完整流程。

支持 Windows 10 2004 或更新版本以及 Windows 11 x64，需要 .NET Framework 4.8。安装包未做 Authenticode 签名，请核对 SHA-256。应用内更新验证签名清单。

## English

- If Windows refuses to switch the target to the foreground, the assistant can continue using controls that support direct background input. If there are no such controls, it pauses and asks you to activate the target window.
- When an image action is blocked before input, the detailed log distinguishes changes to window placement, occlusion, capture recheck failures, and changes to the pixels around the target. The assistant refreshes the controls or image based on the cause.
- Verified image-only clicks, scrolling, and opening a list item in a real Edge window.

Requires Windows 10 version 2004 or later or Windows 11 x64, with .NET Framework 4.8. Verify the installer with SHA-256. In-app updates verify the signed manifest.

[安装版 / Installer](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.13/RCEasyControl-1.7.13-windows-x64-setup.exe) · [便携版 / Portable ZIP](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.13/RCEasyControl-1.7.13-windows-x64-portable.zip) · [SHA-256](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.13/SHA256SUMS.txt)
