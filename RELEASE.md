# RCEasyControl v1.7.1

## 简体中文

- **任务始终在同一个面板里。** 任务开始时，主面板以带动态模糊的过渡收至屏幕顶部，显示当前动作、回执和停止入口。任务结束后飞回原位。异常中断时，面板回到原位后会重新获取焦点。收音时整条常驻栏随音量变化，中英文长提示可以换行。需要澄清时，可以在栏内说出答案、点击选项或打字。
- **优先使用 Chrome 页面上的入口。** 助手优先用可见的搜索框、菜单和结果。控件信息不足时，可根据选定窗口的画面继续定位。遇到阻碍会重新查看，同一个卡点连同初次尝试最多走三种路线。若操作可能已发出，会先核对结果。没有可用办法时，常驻栏会报告原因。
- **前台接管有明确提示。** 屏幕边框标记短时、已授权的前台操作。接管期间暂时拦截普通键鼠输入，避免误触。快速连按两次 **Esc** 可立即停止控制并恢复输入。已发出的动作仍可能生效。
- **扩充英文详细日志。** 日志增加操作与回读、音频采集、连接过程、耗时和错误参数，可复制或导出。**上传诊断日志** 默认关闭。开启后，仅发送新的诊断事件、应用版本、系统和硬件概要与随机安装标识。上传不包含任务内容、窗口标题、截图、音频、文件路径或凭证。

支持 Windows 10 2004 或更新版本及 Windows 11 x64，需要 .NET Framework 4.8。

## English

- **One panel throughout the task.** The main panel moves to the top of the screen with a motion-blur transition, keeping the current action, results, and Stop within reach. It returns when the task ends and requests focus after an interruption. The whole bar responds to microphone level, and longer English and Chinese messages have room to wrap. Answer clarification questions by voice, by selecting an option, or by typing in the bar.
- **Use the controls you see in Chrome.** The assistant prefers visible search fields, menus, and results. It can use the selected window's image when controls provide too little information. If it gets stuck, it can take up to three routes including the original attempt. It checks the result if an action may already have been sent and reports the reason if it cannot continue.
- **Visible foreground control.** A screen border marks brief, authorized input. Ordinary mouse and keyboard input is temporarily blocked to prevent accidental interference. Press **Esc** twice in quick succession to stop control immediately and restore input. Already dispatched actions may still take effect.
- **Expanded English diagnostics.** Copy or export more detail about actions, readbacks, audio capture, connections, timing, and errors. **Upload diagnostic logs** is off by default. If enabled, it sends only new diagnostic events, the app version, basic system and hardware information, and a randomly generated installation ID. Uploads exclude task content, window titles, screenshots, audio, file paths, and credentials.

Requires Windows 10 version 2004 or later or Windows 11 x64, with .NET Framework 4.8.

[安装版 / Installer](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.1/RCEasyControl-1.7.1-windows-x64-setup.exe) · [便携版 / Portable ZIP](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.1/RCEasyControl-1.7.1-windows-x64-portable.zip) · [SHA-256](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.1/SHA256SUMS.txt)
