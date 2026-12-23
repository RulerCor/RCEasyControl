# RCEasyControl v1.5.2

## 简体中文

- Windows 标准采集现在能在 GPU 上裁切指定区域，再读回原始像素。已加载的 RCG 仍优先处理支持的请求，旧版标准采集组件继续兼容。
- 本机 OCR 直接填充 Windows 识别器的灰度位图，减少每次识别的托管内存分配。原像素文字选区、行坐标和语言设置保持一致。
- 画面监看在确认变化达到阈值后即可返回。需要完整变化范围和像素计数的操作仍生成完整结果。
- 浮窗音量条随输入重绘时不再触发布局。主窗口的语音、分析、核对和执行动效复用绘制资源。

## English

- Standard Windows capture can crop a requested region on the GPU before reading back its original pixels. RCG remains preferred for supported requests, and older standard capture components remain compatible.
- Local OCR writes grayscale pixels directly into the Windows recognizer's bitmap, reducing managed allocations while preserving language selection and text coordinates.
- Live monitoring can return once a change meets the configured threshold. Operations that request bounds and pixel counts still compute a full difference summary.
- The floating microphone meter updates without triggering layout. Voice, analysis, verification, and action animations reuse drawing resources.

[安装版 / Installer](https://github.com/RulerCor/RCEasyControl/releases/download/v1.5.2/RCEasyControl-1.5.2-windows-x64-setup.exe) · [便携版 / Portable ZIP](https://github.com/RulerCor/RCEasyControl/releases/download/v1.5.2/RCEasyControl-1.5.2-windows-x64-portable.zip) · [SHA-256](https://github.com/RulerCor/RCEasyControl/releases/download/v1.5.2/SHA256SUMS.txt)
