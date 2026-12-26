# RCEasyControl v1.6.1

## 简体中文

- **更快接续本机增强语音。** 停止后很快再次开始时，可复用已加载的语音模型，减少首段转写的等待。模型会按现有空闲和内存压力策略释放。
- **后台点击与多窗任务更及时。** 支持的经典窗口点击后更快读回结果。多窗任务集中更新时，面板合并可替换的进度状态，让输入和停止更快得到响应。语音停止后的浮条会忽略已取消任务迟到的进度。
- **讲解跟随更快补充选区。** 服务完成回复后即可检查最新画面。实时协作准备大图时缩短了停止请求和新输入等待状态锁的时间。
- **更新交接更可靠。** 缩短安装包的临时路径，减少 Windows 深目录中的交接失败。

支持 Windows 10 2004 或更新版本及 Windows 11 x64，需要 .NET Framework 4.8。应用内更新会核验签名清单和安装包。手动下载时可对照 SHA-256。

## English

- **Resume enhanced local speech faster.** Restarting soon after a stop can reuse the loaded speech model and shorten the wait for the first transcript. The model is released according to the existing idle and memory pressure rules.
- **Get faster feedback from background clicks and multi-window tasks.** Supported classic windows can verify a click sooner. The panel coalesces replaceable progress updates during task bursts so input and stop commands can run sooner. After a voice stop, the status bar ignores late progress from the cancelled task.
- **Send the latest selected view sooner during explanations.** The presenter can check the view as soon as a reply ends. Live collaboration also reduces the time stop requests and new input wait while a large image is being prepared.
- **Improve update handoff.** Shorter temporary installer paths reduce handoff failures in deeply nested Windows directories.

Requires Windows 10 version 2004 or later or Windows 11, x64, with .NET Framework 4.8. In-app updates verify the signed manifest and installer. Use the published SHA-256 checksums for manual downloads.

[安装版 / Installer](https://github.com/RulerCor/RCEasyControl/releases/download/v1.6.1/RCEasyControl-1.6.1-windows-x64-setup.exe) · [便携版 / Portable ZIP](https://github.com/RulerCor/RCEasyControl/releases/download/v1.6.1/RCEasyControl-1.6.1-windows-x64-portable.zip) · [SHA-256](https://github.com/RulerCor/RCEasyControl/releases/download/v1.6.1/SHA256SUMS.txt)
