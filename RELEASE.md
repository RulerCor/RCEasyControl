# RCEasyControl v1.7.3

## 简体中文

- 浏览器任务可以继续使用站内搜索、筛选、排序和翻页。页面标题里的「发布」等字样更少触发误停，候选动作未发出时会尝试其他可用路线。
- Chrome 可在当前标签页填写并提交任务中给出的地址或搜索词。页面变化时重新读取当前内容，再决定下一步。
- 修复托盘开启时语音识别回调可能中断收音的问题。明确的打开应用和显示桌面指令可以在本机处理。
- 可见窗口内的操作使用独立指针、点击反馈和移动拖影。减少动态效果设置也适用于指针。
- 缩短常规动作的回读等待，实时语音结果就绪后立即唤醒任务，取消时可以中断标准窗口采集的等待。

支持 Windows 10 2004 或更新版本及 Windows 11 x64，需要 .NET Framework 4.8。

## English

- Browser tasks can use site search, filters, sorting, and pagination. Page titles are less likely to interrupt routine navigation. If an action was rejected before delivery, the task can try another available route.
- Chrome can fill and submit an address or search phrase from the request in the current tab. Tasks read the updated page before choosing the next step.
- Fixed an issue that could interrupt speech recognition while the tray icon was active. Explicit requests to open an app or show the desktop can run locally.
- Actions in visible windows use a separate pointer with click feedback and a motion trail. The pointer respects reduced-motion settings.
- Reduced the wait before reading back routine actions. Realtime speech results wake the task as soon as they arrive, and standard window capture can stop waiting when a task is canceled.

Requires Windows 10 version 2004 or later or Windows 11 x64, with .NET Framework 4.8.

[安装版 / Installer](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.3/RCEasyControl-1.7.3-windows-x64-setup.exe) · [便携版 / Portable ZIP](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.3/RCEasyControl-1.7.3-windows-x64-portable.zip) · [SHA-256](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.3/SHA256SUMS.txt)
