# RCEasyControl v1.7.4

## 简体中文

- 桌面动作已发出但暂时无法确认结果时，详细日志会记录为「结果未知」。任务根据最新观察继续，保留投递记录以避免重复发送同一动作。
- 读不到可用控件时，任务会尝试获取已授权窗口的画面，并根据画面定位下一步。
- 检测到网页可能仍在加载时，任务会短暂等待并重新观察，再决定如何继续。

支持 Windows 10 2004 或更新版本及 Windows 11 x64，需要 .NET Framework 4.8。

## English

- When an action was sent and its result cannot be confirmed, RCEasyControl logs the outcome as unknown. The task continues from a fresh observation and keeps a record of the action to avoid sending it twice.
- If accessible controls are unavailable, the task can capture the authorized window and use the image to locate the next target.
- When a web page may still be loading, the task waits briefly and observes it again before deciding how to proceed.

Requires Windows 10 version 2004 or later or Windows 11 x64, with .NET Framework 4.8.

[安装版 / Installer](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.4/RCEasyControl-1.7.4-windows-x64-setup.exe) · [便携版 / Portable ZIP](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.4/RCEasyControl-1.7.4-windows-x64-portable.zip) · [SHA-256](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.4/SHA256SUMS.txt)
