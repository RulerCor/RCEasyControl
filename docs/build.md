# 构建与测试 · Build and test

[中文](#准备工作) · [English](#prerequisites) · [安装器 / Setup](../setup/README.md)

## 准备工作

使用 Windows 10 2004 或更新版本的 x64 系统，或 Windows 11 x64。需要 .NET Framework 4.8、Windows PowerShell 5.1 或 PowerShell 7、Visual Studio 2022 或 Build Tools 2022。请选择「使用 C++ 的桌面开发」、MSVC x64 工具、MSBuild、Roslyn C# 编译器和 Windows 11 SDK 10.0.26100 或更高版本，包含 `Windows.winmd` 和 C++/WinRT。开发测试环境使用 Windows SDK 10.0.26100 和 PowerShell 7。

在源码根目录运行下列命令。构建会自动查找工具链，先编译 C++20 标准采集 DLL，再编译 WPF 应用。标准版独立运行，无需网络、图形插件、下载语音包或设置模型。

```powershell
.\build.ps1
Copy-Item .\Connect-Codex.cmd, .\THIRD-PARTY-NOTICES.txt .\bin\
Copy-Item .\docs\portable.md .\bin\README.md
.\bin\RCEasyControl.exe
```

发布标准版时保留 `RCEasyControl.exe`、`RCEasyControl.Capture.dll`、`THIRD-PARTY-NOTICES.txt`。可附上连接脚本和使用说明。请勿直接打包整个 `bin` 目录。构建安装器请参阅 [Setup](../setup/README.md)。

`FrameApi.h` 定义可选图形模块的接口。带 RCG API 的安装包和便携包附带 `RCEasyControl.Graphics.dll` 的二进制。仅在文件与 `GraphicsBridge.cs` 中固定的 SHA-256 匹配时加载。可将匹配此版本的 DLL 复制到 `bin` 进行对照测试，或保持目录里没有该文件。用 `RCEASYCONTROL_CAPTURE=standard` 启动应用也能切回标准路径。

源码按 [MITNC](../LICENSE) 非商业许可公开。主程序图标、安装器插画及第三方组件的范围见随包声明。完整安装器构建需要 `assets/strata.jpg` 与 `RCEasyControl.ico`。发布版内附已校验的专有图形二进制。加速引擎的实现不在公开代码树中。

## 运行测试

在可交互的普通 Windows 会话中安装 Node.js 24、Windows 中英文 OCR、桌面语音识别与语音合成语言组件。图形组需要支持 Windows Graphics Capture 和 Direct3D 11 的桌面。测试会打开自建表单和遮挡窗口。涉及前台和鼠标采样的检查建议在空闲测试机上运行。部分组使用独立桌面。测试目录保留在 `bin` 下供诊断。

```powershell
.\test.ps1
.\test.ps1 -ManagedOnly -Only ProviderProxyChecks,RealtimeProxyChecks,ConsumerChecks,ListeningChecks,DirectRequestChecks
.\test.ps1 -ManagedOnly -Only NavigationChecks,ContextHintChecks,GlassBackdropChecks,AcrylicCompanionChecks,GuideMotionChecks,SharingPanelChecks,AuxVisualChecks
.\test.ps1 -ManagedOnly -Only ParallelRequestChecks,ForegroundTurnChecks,TraceBookChecks,VoiceMemoryChecks
.\test.ps1 -ManagedOnly -Only SpeechRouteChecks,SpeechTurnChecks,SpeechIntakeChecks,GeminiSpeechProtocolChecks,OpenAiSpeechProtocolChecks
.\test.ps1 -ManagedOnly -Only BackgroundChecks,ParallelChecks,TargetSignalsChecks
.\test.ps1 -ManagedOnly -Codex -Installer -Benchmark -SpeechPack "$env:LOCALAPPDATA\RCEasyControl\Voice\zh-en-1"
```

- `-ManagedOnly` 沿用已有标准采集 DLL，仍会重新构建托管程序。`PickedSurfaceChecks` 使用单独目录和测试专用编译宏生成离屏原生夹具，需要完整编译工具。不要将该目录中的二进制文件用于发行。`-Only` 选择测试组，额外组仍需传入对应开关。
- `-Codex` 需要可用的 Codex CLI。测试使用独立临时配置进行 MCP 发现、注册和移除。请勿同时在其他窗口注册或删除同名服务。
- `-Installer` 使用隔离的本地测试目录模拟安装、修复、更新、回滚、故障恢复与卸载。构建路径请尽量简短。
- `-Benchmark` 增加桌面测量和合成音频识别。能完成识别与转写准确是两个指标，查看日志中的原文和结果。
- `-SpeechPack` 指向已安装并能通过校验的增强语音目录。可在应用中 [安装或导入](guide.md#语音与浮窗)。测试输入为合成声音。模型规划测试使用本机模拟服务。
- 服务商网络测试使用自建的本机 HTTP 服务和模拟代理，验证路由、异常、取消和实时连接握手。部分测试需要本机 IPv4 地址以避开回环地址的强制直连，不发送真实密钥或更改 Windows 代理。大规模的下载失败测试可能运行一分多钟。

### 分开复测任务调度、规划和图形

从源码根目录运行。每次写入新的 `bin/tasks-*` 目录。前两行使用隔离桌面的自建窗口。最后两行要先放入本版本的两个采集 DLL，并允许在当前桌面用非激活测试窗测量图形。请让图形测试依次运行。

```powershell
.\tests\Measure-Tasks.ps1 -Test Parallel -Rounds 20 -Batches 5
.\tests\Measure-Tasks.ps1 -Test Planning -Rounds 30 -Batches 4 -DelayMs 80
.\tests\Measure-Tasks.ps1 -Test Graphics -InputDesktop -Windows 3 -Rounds 24
.\tests\Measure-Tasks.ps1 -Test Graphics -InputDesktop -Windows 6 -Rounds 24
```

- **Parallel** 每批开六个独立的练习窗口。固定六份本地任务，每份先填写目的地，再点查询并核对新结果。改变同时放行的任务数，轮换各条件的顺序。每个条件另有两次预热。查看单份任务的排队、实际执行和完成时间，以及六个窗口全部完成所需的时间。
- **Planning** 使用同一隔离表单，对比本地单步点击与两种确定的回环回复。模拟服务只在本机监听，每个任务对话两次，先决定点击，再根据回读标签给出完成信号。设置的等待会分别加在每次回复上。输出可以说明往返次数的影响，不能衡量云服务或真实模型的表现。
- **Graphics** 每次同时读三或六个目标。比较标准采集与 RCG，分别获取预览和原图。每个条件测两批，轮换前后顺序，冷启动、预热、缩放和窗口关闭单列。每批记录逐窗、逐轮与汇总 CSV。预览需要可读取全部像素，原图保留同一帧的预览。此处未做 JPEG 编码。
- 三组测试均由程序认可预定的自建测试对象，未计入人工响应时间。两种桌面请分开理解，切勿把图形吞吐量换算为任务数。

### 复测响应、语音和兼容性

先运行根目录的 `build.ps1`。所有示例仅使用自建窗口、合成文字与合成音频。测量优先选空闲测试机，逐条执行，避免同时运行其他图形负载。框选识字的 `-Edge` 开关用于把自建图案窗口置于显示器边缘。网页测试单独启动 Microsoft Edge、本机回环网页及临时浏览器配置。

```powershell
.\tests\Measure-LocalLatency.ps1 -Rounds 200 -FeedbackRounds 100 -WindowCapture
.\tests\PrivacyPerf.ps1 -Pairs 120
.\tests\run-compatibility.ps1
.\tests\run-webmatrix.ps1 -Runs 2 -CaptureDll .\bin\RCEasyControl.Capture.dll
.\tests\Invoke-VoiceEndToEnd.ps1 -CapturePath .\bin\RCEasyControl.Capture.dll
.\tests\Invoke-ChooseVoice.ps1 -Engine windows
```

`-WindowCapture` 在当前桌面增加自建表单的颜色反应测试。省略开关可只进行隔离桌面的控件测试和刷新率查询。未安装 RCG 时，默认采集可退回标准实现。比较路径时请核对 CSV 的 `frame_route`。隐私测试将托管源码复制到单独的实验目录，在测试副本内改变确认前检查并行度。用 `-Case production` 只验证程序默认路径。

有可选组件时，还可以运行以下独立检查。在 PowerShell 中将 `$pack` 设为已校验的增强语音目录。语音实验会使用合成数据，不需要话筒。框选识字实采集使用标准 DLL 和配套的图形 DLL。ABI 测试使用 x64 MinGW-w64 的 g++，读取用户指定的已验证插件。公开 C++ 示例也可用 [PowerShell 7 和 MSVC 编译](rcg-api.md)。

```powershell
$pack = Join-Path $env:LOCALAPPDATA 'RCEasyControl\Voice\zh-en-1'
.\tests\Invoke-ChooseVoice.ps1 -PackPath $pack
.\tests\Invoke-ThreadVoiceBench.ps1 -Pack $pack -RunName warm -Pairs 4
.\tests\run-readtiny.ps1 -Edge
.\examples\test-rcg.ps1 -CurrentDesktop
.\tests\Run-RcgApiV2Tests.ps1 -InputDesktop
.\build.ps1 -ManagedOnly -TestMain ScaledFormChecks -TestSources tests/ScaledFormChecks.cs,tests/GraphicsChecks.cs
.\bin\ScaledFormChecks.exe --own-windows
```

最后两行需要 1.3.1 配套的 RCG DLL。测试只创建并采集自己的置底窗口，使用独立整数面积积分比对整幅 RGB、透明度与行距。它还验证竖窗、奇数尺寸、系统边框、4K 回退、精确原图、取消、回调与自有缓冲的一致性。若系统暂时无法按时完成绘制，生产程序会切换到系统采集。测试要求观察到预期路线，遇到回退会明确报告。

原生 ABI 回归要求图形模块报告 `RcgWatchPlane`（512）并导出 `RcgWatchPlaneV2`。测试将合法输出结构的载荷字段预填为非零值，检查 Read V1/V2 遇到无效请求时的清理。每次取消用例都传入独立的预置自动重置事件，检查 Read、Visit、Pair 和各观察入口的失败结果及零回调。整窗和框选的 WatchPlane 用例使用自建窗口，检查显式字节行距、右下边界的逐行像素、非法框及宿主拒绝。

### 采集与语音专项测试

`test.ps1` 包含对宿主回调收尾时取消的内存回归、合成选区的英文 OCR、设置页拒绝替换与取消选档测试。实际档案、模块和多窗口基准可另行测试。

- [取消与原图交付](../tests/latecancel/README.md)直接编译 DirectView.cs。用内存替身验证取消、回调顺序和非法元数据。
- [真实离线包修复](../tests/voice/README.md)需要单独下载两份校验匹配的原始归档。它使用临时目录，无需真实音频。
- [选区与像素](../tests/geometry/README.md)、[跨窗回调](../tests/interleave/README.md)和[观察行距](../tests/plane/README.md)需要 PowerShell 7、MinGW-w64 x64 和单独的可信加速模块。未传入 `-InputDesktop` 时只编译。每次只跑一套桌面采集，测试时保持桌面解锁。

### 重复测量采集

```powershell
.\build.ps1 -ManagedOnly -TestMain GraphicsChecks -TestSources tests/GraphicsChecks.cs
.\bin\GraphicsChecks.exe 80
```

在已构建标准模块的目录运行。程序会自行检测可选插件。插件通过加载检查时交替测量两条路径，其他情况下仅测标准路径。测量解释和局限见 [性能与测试](performance.md)。

## Prerequisites

Use x64 Windows 10 version 2004 or later, or Windows 11, with .NET Framework 4.8, PowerShell 5.1 or 7 and Visual Studio 2022 or Build Tools 2022. Include Desktop development with C++, the x64 MSVC tools, MSBuild, the Roslyn C# compiler and Windows 11 SDK 10.0.26100 or newer with `Windows.winmd` and C++/WinRT. The development machine used SDK 10.0.26100 and PowerShell 7.

Run the [first command block](#准备工作) at the repository root. The script locates the toolchain, builds the C++20 capture DLL and compiles the WPF application. A standard build runs offline without the optional graphics module, speech downloads or a model. Distribute `RCEasyControl.exe`, `RCEasyControl.Capture.dll` and `THIRD-PARTY-NOTICES.txt`. Add the connection script and guide as needed. Keep the remaining `bin` contents out of packages. See [Setup](../setup/README.md) for installer instructions.

`FrameApi.h` describes the optional module interface. Accelerated packages include the matching binary `RCEasyControl.Graphics.dll`. The loader checks the pinned SHA-256 in `GraphicsBridge.cs` before use. Copy that DLL beside the built app for a comparison, or leave it out for standard capture. Launching with `RCEASYCONTROL_CAPTURE=standard` also selects standard capture.

### Running the tests

Use the [test commands above](#运行测试) in an interactive Windows session with Node.js 24 and Windows English and Chinese OCR, speech recognition and synthesis components. The graphics tests need Windows Graphics Capture and Direct3D 11. Use an idle desktop for focus and cursor checks. Tests create their own sample windows. Some run on a separate desktop. Scratch data remains under `bin` for diagnosis.

- `-ManagedOnly` rebuilds managed code and reuses the native DLL. `PickedSurfaceChecks` still compiles a separate native fixture with a test-only define. Never ship that copy. `-Only` selects named groups. Include switches for optional groups.
- `-Codex` uses the installed CLI with disposable configuration for discovery, registration and removal. Avoid simultaneous changes to the same server.
- `-Installer` tests isolated setup, repair, upgrade, recovery, rollback and removal. A short local build path helps.
- `-Benchmark` adds desktop timing and synthesized speech tests. Inspect the reference and transcript separately from recognition completion.
- `-SpeechPack` takes an installed and verified [enhanced voice directory](guide.md#语音与浮窗). The input is synthetic. Planner and download fault tests use local servers. Allow over a minute for interrupted download tests.

To [repeat the capture benchmark](#重复测量采集), build the standard module first. The program checks whether the optional plugin can be loaded. It alternates both paths when the plugin loads and tests standard capture alone otherwise. See [measurements and limitations](performance.md).
