# 响应速度与资源占用 · Performance

[中文](#先看场景) · [English](#reading-the-results) · [复测 / Reproduction](build.md)

## 先看场景

对普通表单，先只读控件。需要看排版或图形时，再勾选「附带画面」。要等应用出结果，可以用「等待出现」指定结果文字。没有变化的截图、重复上传整页内容和固定的长暂停都会增加用时。

下列数据来自 1.0 开发及发布测试，在 Windows build 26300、AMD Radeon 780M、16 个逻辑处理器、.NET Framework 4.8.1 的一台电脑上分轮取得。使用自建应用与合成声音。P50 是中位数，P95 是第 95 百分位。时间均为毫秒。各项测量范围不同，不能相加得到一次完整任务的用时。人工核对、远端网络和模型生成均未计时。

### 后台执行

将另一个窗口置于 WinForms 表单上方，分别测试部分和完全遮挡。每种遮挡下连续执行 25 对两步、三步操作，共 100 批。一次发行前测试中，部分遮挡的两步、三步耗时中位数是 33.27 和 50.59，完全遮挡为 31.97 和 47.28。1,354 次前台和指针采样未发现变化。最小化表单拒绝读取和批量操作。目标程序仍然可能自行激活或弹窗。

一次独立扫描测量中，4 项和 84 项控件的读取中位数分别为 6.69 和 61.64，各测 31 次。辅助功能的响应时间取决于提供方。隔离桌面的 Edge 本地表单实验中，部分操作约两秒，首次读取偶尔只显示浏览器外壳，画面采集也受到跨进程窗口限制。不能将练习窗数据外推到浏览器、每个 WPF 程序或游戏。

### 并行和结果通知

六个独立进程各开一个练习窗，分别运行串行和并行任务。每种情形的两种调度方式各 8 批，每批 6 项，共 288 项，填写、点击和结果全部独立核对通过。以下为同一轮对照，批耗时和单项耗时分别统计。

| 场景 / Six jobs per batch | 串行整批 P50 / Serial | 并行整批 P50 / Parallel | 单项 P95 串行 → 并行 / Per job |
| --- | ---: | ---: | ---: |
| 纯控件 / Controls | 222.47 | 109.82 | 40.22 → 113.02 |
| 暂停 500 ms / Timed pause | 3,305.06 | 645.23 | 562.27 → 655.56 |
| 等待 450–540 ms 的结果 / Wait for results | 3,231.01 | 635.45 | 582.06 → 643.14 |

在另外两轮试验中，让第六窗卡在读取或点击，另外五窗都能完成。停止只能阻止后续操作，已送到应用的点击可能在它恢复响应后才生效。

多任务能重叠等待时间，单项的尾部延迟可能升高。只追求单次响应时，减少同时执行的任务数。同一程序实例内指向相同目标的执行任务始终排队。

应用没有立即给出结果时，程序可临时订阅目标窗口的名称、数值变更通知。收到通知后仍会重新读取控件。同时保留 50–400 ms 定时复查。单独的六窗实验中，每种条件 36 项，正常通知下从结果发布到读到结果的 P50 / P95 从 139 / 403 缩至 9 / 89。每项测试进程与六个目标进程的平均总 CPU 时间从 127 增至 139。提供方静默时，P50 / P95 从 102 / 388 变为 141 / 403，CPU 时间从 97 增至 112。遇到这种应用可在启动前设 `RCEASYCONTROL_WAIT=poll`。OCR 路径仅定时复查。

### 读取画面

标准采集使用 [Windows Graphics Capture](https://learn.microsoft.com/windows/uwp/audio-video-camera/screen-capture) 和 [Direct3D 11](https://learn.microsoft.com/windows/win32/direct3d11/atoc-dx-graphics-direct3d-11)。可选模块在合适的窗口上复用资源、减少 GPU 到 CPU 的传输量，也可为部分经典小窗选择单独的采集方式。两条路径都使用公开的 Windows 接口。此测试没有测量任何第三方私有接口。

| 目标尺寸 / Source | 标准 P50 / P95 | 加速 P50 / P95 | 平均进程 CPU 时间 标准 → 加速 / Mean CPU |
| --- | ---: | ---: | ---: |
| 788 × 559 | 43.48 / 65.72 | 24.64 / 27.14 | 8.79 → 10.16 |
| 1920 × 1080 | 57.10 / 65.33 | 53.74 / 60.78 | 19.14 → 14.45 |
| 2560 × 1440 | 53.44 / 73.97 | 44.61 / 51.97 | 22.85 → 14.65 |
| 3840 × 2160 | 73.85 / 87.60 | 52.28 / 70.05 | 33.79 → 11.72 |

每种尺寸、每条路径预热两次后各测 80 次，交替顺序。每次让目标绘出新的色块，验证捕获帧中的颜色，含预热共 656 次均通过。计时从扫描开始到 JPEG 编码完成，包括隐私检查和缩放。4K 指目标窗尺寸，输出是 1440 × 810 的预览图。首次初始化单独统计，这次 4K 首次调用分别为 93 和 119。均值 CPU 时间不含目标、桌面合成器或 GPU。小窗 CPU 时间略有增加，个别窗口边框外观可能不同。需要更高精度的图像定位会另行复查。设置 `RCEASYCONTROL_CAPTURE=standard` 后重启可比较标准路径。

### 语音

使用可选的本机增强语音模型，将预录的合成声音按真实时间送入听写流程。在模型完成预热后取同一组 11 句短语，末尾各保留不同长度的停顿。以松开 F8 到可编辑草稿的间隔计时。

| 保留的尾部停顿 / Trailing pause | P50 | 该组最长 / Maximum |
| --- | ---: | ---: |
| 100 | 169 | 265 |
| 200 | 138 | 160 |
| 400 | 112 | 120 |

这些短语的 33 次草稿全部符合预期。较长的停顿给了识别器更多处理时间。首次启动和空闲约一分钟后重新加载可能需要数秒。一次冷启动约 7 秒。加载后的语音进程曾占用约 269 MiB 私有内存，空闲后释放。

独立测试包含 121 条合成音频，其中 120 条有语音，105 条转写经标点和空白等归一化后与原文一致。68 条支持的指令中，57 条草稿逐字一致，59 条操作等价。47 条反例均未被当成可执行步骤。另有 6 条超出支持范围，能产生草稿，必须人工核对。这些数据不能代表真人口音、噪声、远场麦克风或所有否定表达。单击听写碰到较长停顿可能提前结束，多步操作建议持续按住 F8。

### 空闲占用和 MCP 数据量

分别静置 45 秒，每秒采样一次。延迟枚举窗口的离屏空白 WPF 面板进程工作集中位数为 92.1 MiB。完成初始化但没有授权窗口的 MCP 进程工作集中位数为 30.7 MiB。两次测量中进程 CPU 计数器均未记录可测增量。打开目标、语音模型、持续观察或截图会改变占用。

86 项控件的样窗连续观察 9 次，按变化程度对比完整与增量响应。三种情形下，UTF-8 标准输出字节数下降约 86%–87%。每次仍然重新扫描和校验窗口。只统计传输字节数，模型用量和端到端响应速度需要分别测量。

## Reading the results

Start with controls alone. Add an image when the layout matters and wait for distinctive result text when the application needs time. Avoid repeatedly uploading an unchanged page.

Measurements come from separate 1.0 development and release tests on one Windows build 26300 machine with Radeon 780M graphics, 16 logical processors and .NET Framework 4.8.1. Tests used generated windows and synthetic speech. Times are in milliseconds. P50 is the median and P95 is the 95th percentile. Human review, remote network latency and model generation are excluded.

**Background actions.** A WinForms test ran 25 consecutive pairs of two- and three-step operations under partial cover, then another 25 under full cover. Median times were 33.27 and 50.59 with partial cover, 31.97 and 47.28 with full cover. No focus or pointer transitions were detected across 1,354 samples. Minimized targets were rejected. An app can still bring itself to the front. Separate 31-scan medians were 6.69 for four controls and 61.64 for 84. A local Edge form on a separate desktop sometimes exposed only the browser shell on first read. Some accessibility actions took around two seconds. Cross-process content limited capture.

**Parallelism.** The [six-window table](#并行和结果通知) compares eight batches per condition, each with six processes and independent fill, click and result checks. All 288 jobs verified. In two separate runs a blocked sixth target did not prevent the other five from completing. A delivered click may take effect when an app recovers even after cancellation. Running tasks together can reduce overall time and increase individual tail latency. Jobs aimed at one window queue in the same instance.

**Result detection.** Temporary name and value notifications trigger a fresh control check. The 50–400 ms timer remains active as a fallback. A separate six-window comparison used 36 jobs per condition. With notifications, result-to-detection P50 / P95 fell from 139 / 403 to 9 / 89. Combined CPU time per job increased from 127 to 139. With a silent provider, detection changed from 102 / 388 to 141 / 403 and CPU time from 97 to 112. Set `RCEASYCONTROL_WAIT=poll` before launch to use the timer alone. OCR uses timer checks.

**Images.** The [capture table](#读取画面) compares the standard and optional paths using public Windows interfaces. Each path had two warmups and 80 alternating timed reads per size. A new color swatch was validated for all 656 updates. The measurement includes a control scan, privacy checks, capture, scaling and JPEG encoding. A 4K source produces a 1440 × 810 preview. Its first call took 93 on the standard path and 119 with acceleration, outside the timed loops. Mean process CPU time excludes the target app, compositor and GPU. Small forms can use more CPU and title bars may render differently. Pointing requires additional checks. Use `RCEASYCONTROL_CAPTURE=standard` to select the standard path. No private third-party interfaces were measured.

**Speech.** The [speech table](#语音) measures F8 release to editable draft with a warm bilingual model. Each group used the same 11 synthesized phrases played in real time. Keeping 100, 200 or 400 ms of trailing silence gives the recognizer progressively more time before release. All 33 drafts matched the expected commands. A cold start took about seven seconds in one test. The loaded worker used around 269 MiB of private memory. It unloads after about one minute of inactivity.

A separate 121-clip trial included 120 voiced clips. Normalized transcripts matched in 105 cases. Among 68 supported commands, 57 scripts matched literally and 59 matched by operation. All 47 negative cases were rejected. Six out-of-scope phrases also produced drafts. Always review the draft. The sample cannot predict performance with a live microphone, different accents, noise or long pauses. Hold F8 through a correction.

**Idle footprint.** In separate 45-second runs sampled at 1 Hz, an offscreen WPF panel with deferred window enumeration had a median working set of 92.1 MiB. An initialized MCP process with no target had a median of 30.7 MiB. Neither CPU counter showed a measurable increase. Voice, active observation and capture change the workload.

**MCP.** With 86 controls and nine observations, incremental responses reduced UTF-8 stdout bytes by about 86–87% in three test cases. Every observation still scans and validates the window. Transport savings alone do not establish model token savings or end-to-end latency.
