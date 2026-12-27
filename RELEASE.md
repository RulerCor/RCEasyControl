# RCEasyControl v1.7.6

## 简体中文

- 桌面任务遇到窗口加载、控件变化或模型选择了不可用的动作时，会重新查看同一窗口，并根据最新控件或已授权的画面尝试继续。
- 正常切到目标窗口的前台后，任务可以继续。前台激活失败时，会尝试可用的后台控件。已发送但结果未知的动作会写入回执，后续步骤根据新观察继续。
- 窗口控件在读取过程中临时失效时，会短暂等待并重新读取一次。
- 窗口定位优先采用匹配的名称和标题，输入拼写接近时再尝试纠正。
- 优化流式语音缓冲区复用，减少连续音频帧的内存分配。

支持 Windows 10 2004 或更新版本及 Windows 11 x64，需要 .NET Framework 4.8。

## English

- Desktop tasks can recover from loading windows, changed controls, and unavailable proposed actions by rechecking the same window and using current controls or an authorized screenshot.
- Tasks can continue after the target comes to the foreground. When foreground activation fails, the app can try an available background control. Actions with unknown results are recorded, and subsequent steps use a fresh observation.
- If a window control becomes temporarily unavailable during an observation, the app waits briefly and reads the window again.
- Window selection prioritizes matching names and titles before considering spelling corrections.
- Streaming voice reuses PCM buffers to reduce allocation during consecutive audio frames.

Requires Windows 10 version 2004 or later or Windows 11 x64, with .NET Framework 4.8.

[安装版 / Installer](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.6/RCEasyControl-1.7.6-windows-x64-setup.exe) · [便携版 / Portable ZIP](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.6/RCEasyControl-1.7.6-windows-x64-portable.zip) · [SHA-256](https://github.com/RulerCor/RCEasyControl/releases/download/v1.7.6/SHA256SUMS.txt)
