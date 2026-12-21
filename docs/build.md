# 构建与测试 · Build and test

[中文](#准备工作) · [English](#prerequisites) · [安装器 / Setup](../setup/README.md)

## 准备工作

使用 Windows 10 2004 或更新版本的 x64 系统，或 Windows 11 x64。需要 .NET Framework 4.8、Windows PowerShell 5.1 或 PowerShell 7、Visual Studio 2022 或 Build Tools 2022。请选择「使用 C++ 的桌面开发」、MSVC x64 工具、MSBuild、Roslyn C# 编译器和 Windows 10/11 SDK，包含 `Windows.winmd` 和 C++/WinRT。开发测试环境使用 Windows SDK 10.0.26100 和 PowerShell 7。

在源码根目录运行下列命令。构建会自动查找工具链，先编译 C++20 标准采集 DLL，再编译 WPF 应用。标准版独立运行，无需网络、图形插件、下载语音包或设置模型。

```powershell
.\build.ps1
Copy-Item .\Connect-Codex.cmd .\bin\
Copy-Item .\docs\portable.md .\bin\README.md
.\bin\RCEasyControl.exe
```

发布标准版时只需要 `RCEasyControl.exe`、`RCEasyControl.Capture.dll`，可附上面复制的两份文件。请勿直接打包整个 `bin` 目录。构建安装器请参阅 [Setup](../setup/README.md)。

`FrameApi.h` 定义可选图形模块的接口。首发安装包和便携包附带 `RCEasyControl.Graphics.dll` 的二进制。仅在文件与 `GraphicsBridge.cs` 中固定的 SHA-256 匹配时加载。可将正式包的 DLL 复制到 `bin` 进行对照测试，或保持目录里没有该文件。用 `RCEASYCONTROL_CAPTURE=standard` 启动应用也能切回标准路径。

## 运行测试

在可交互的普通 Windows 会话中安装 Node.js 24、Windows 中英文 OCR、桌面语音识别与语音合成语言组件。图形组需要支持 Windows Graphics Capture 和 Direct3D 11 的桌面。测试会打开自建表单和遮挡窗口。涉及前台和鼠标采样的检查建议在空闲测试机上运行。部分组使用独立桌面。测试目录保留在 `bin` 下供诊断。

```powershell
.\test.ps1
.\test.ps1 -ManagedOnly -Only BackgroundChecks,ParallelChecks,TargetSignalsChecks
.\test.ps1 -ManagedOnly -Codex -Installer -Benchmark -SpeechPack "$env:LOCALAPPDATA\RCEasyControl\Voice\zh-en-1"
```

- `-ManagedOnly` 沿用已有标准采集 DLL，仍会重新构建托管程序。`-Only` 选择测试组，额外组仍需传入对应开关。
- `-Codex` 需要可用的 Codex CLI。测试使用独立临时配置进行 MCP 发现、注册和移除。请勿同时在其他窗口注册或删除同名服务。
- `-Installer` 使用隔离的本地测试目录模拟安装、修复、更新、回滚、故障恢复与卸载。构建路径请尽量简短。
- `-Benchmark` 增加桌面测量和合成音频识别。能完成识别与转写准确是两个指标，查看日志中的原文和结果。
- `-SpeechPack` 指向已安装并能通过校验的增强语音目录。可在应用中 [安装或导入](guide.md#安装增强语音)。测试输入为合成声音。模型规划测试使用本机模拟服务。
- 测试会使用回环网络模拟请求、异常和断线。大规模的下载失败测试可能运行一分多钟。

### 重复测量采集

```powershell
.\build.ps1 -ManagedOnly -TestMain GraphicsChecks -TestSources tests/GraphicsChecks.cs
.\bin\GraphicsChecks.exe 80
```

在已构建标准模块的目录运行。程序会自行检测可选插件并交替测量两条路径。测量解释和局限见 [性能与测试](performance.md)。

## Prerequisites

Use x64 Windows 10 version 2004 or later, or Windows 11, with .NET Framework 4.8, PowerShell 5.1 or 7 and Visual Studio 2022 or Build Tools 2022. Include Desktop development with C++, the x64 MSVC tools, MSBuild, the Roslyn C# compiler and a Windows SDK with `Windows.winmd` and C++/WinRT. The development machine used SDK 10.0.26100 and PowerShell 7.

Run the [first command block](#准备工作) at the repository root. The script locates the toolchain, builds the C++20 capture DLL and compiles the WPF application. A standard build runs offline without the optional graphics module, speech downloads or a model. Distribute just `RCEasyControl.exe` and `RCEasyControl.Capture.dll`, optionally with the two copied files. Keep the remaining `bin` contents out of packages. See [Setup](../setup/README.md#english) for installer instructions.

`FrameApi.h` describes the optional module interface. Official packages include the binary `RCEasyControl.Graphics.dll`. The loader checks the pinned SHA-256 in `GraphicsBridge.cs` before use. Copy that DLL beside the built app for a comparison, or leave it out for standard capture. Launching with `RCEASYCONTROL_CAPTURE=standard` also selects standard capture.

### Running the tests

Use the [test commands above](#运行测试) in an interactive Windows session with Node.js 24 and Windows English and Chinese OCR, speech recognition and synthesis components. The graphics tests need Windows Graphics Capture and Direct3D 11. Use an idle desktop for focus and cursor checks. Tests create their own sample windows. Some run on a separate desktop. Scratch data remains under `bin` for diagnosis.

- `-ManagedOnly` rebuilds managed code and reuses the native DLL. `-Only` selects named groups. Include switches for optional groups.
- `-Codex` uses the installed CLI with disposable configuration for discovery, registration and removal. Avoid simultaneous changes to the same server.
- `-Installer` tests isolated setup, repair, upgrade, recovery, rollback and removal. A short local build path helps.
- `-Benchmark` adds desktop timing and synthesized speech tests. Inspect the reference and transcript separately from recognition completion.
- `-SpeechPack` takes an installed and verified [enhanced voice directory](guide.md#dictate-and-review). The input is synthetic. Planner and download fault tests use local servers. Allow over a minute for interrupted download tests.

To [repeat the capture benchmark](#重复测量采集), build the standard module first. The program checks for the optional plugin and alternates the two paths when present. See [measurements and limitations](performance.md).
