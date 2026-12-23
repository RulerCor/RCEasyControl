# RCEasyControl v1.4.1

## 简体中文

- 修复切换已保存模型时的一类设置文件占用问题。允许删除共享的读取者可以继续读取旧快照，同时应用原子保存新设置。
- 修正目标选择器、拖选提示和常用语音状态混用中英文的问题。展开目标选择器即可查看如何固定窗口，或恢复跟随当前应用。
- 实时语音初始化期限延长至 12 秒。详细日志记录代理 CONNECT、WebSocket 升级、会话确认和超时阶段，连接失败时继续使用本机转写。
- 详细日志的预览、复制、导出及匿名耗时摘要统一使用英文。紧凑日志面板优先显示内容，复制日志遇到剪贴板忙时会短暂重试。

## English

- Fixed a settings-file contention case when switching saved models. Readers that allow delete sharing can finish reading their existing snapshot while the app commits the new settings atomically.
- Fixed mixed-language text in the target picker, drag feedback, and common voice states. Expand the target picker for instructions on pinning a window and returning to the active app.
- Realtime voice now allows up to 12 seconds to initialize. Diagnostics record proxy CONNECT and WebSocket upgrade statuses, session confirmation, and timeouts. Local transcription remains available when the connection fails.
- Detailed log previews, copies, exports, and anonymous timing summaries use English. Compact log panels show the preview first, and copying retries briefly if the clipboard is busy.

[安装版 / Installer](https://github.com/RulerCor/RCEasyControl/releases/download/v1.4.1/RCEasyControl-1.4.1-windows-x64-setup.exe) · [便携版 / Portable ZIP](https://github.com/RulerCor/RCEasyControl/releases/download/v1.4.1/RCEasyControl-1.4.1-windows-x64-portable.zip) · [SHA-256](https://github.com/RulerCor/RCEasyControl/releases/download/v1.4.1/SHA256SUMS.txt)
