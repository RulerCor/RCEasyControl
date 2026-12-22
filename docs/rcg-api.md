# RCG API (RC Graphics API)

RCG API 是 RCEasyControl 的可选 Windows x64 单窗口采集 ABI。SDK 可随主程序源码单独提供。RCEasyControl 的标准采集可独立构建和运行，通过公开的 Windows Graphics Capture 与 Direct3D 11 获取画面。省略 `RCEasyControl.Graphics.dll` 或启动前设置 `RCEASYCONTROL_CAPTURE=standard` 即可使用标准路径。[接口头文件](../FrameApi.h) · [构建标准版](build.md)

## 构建和运行示例

需要 Windows 10 2004 或更新版本的 x64 系统、.NET Framework 4.8、PowerShell 7，以及 Visual Studio 2022 或 Build Tools 2022 的 x64 MSVC、Windows SDK 和 Roslyn。示例只创建一个非激活、置底的测试窗口，使用程序绘制的色块校验像素。脚本默认在隔离桌面运行，构建产物写入 `bin/rcg-sdk/`。[RcgWindow.cpp](../examples/RcgWindow.cpp) · [test-rcg.ps1](../examples/test-rcg.ps1)

将与当前源码匹配的 `RCEasyControl.Graphics.dll` 放在源码根目录的 `bin` 中，从根目录运行。

```powershell
.\examples\test-rcg.ps1
```

脚本默认读取 `GraphicsBridge.cs` 固定的 SHA-256，也可传入由 DLL 提供方通过可信渠道给出的摘要。校验通过后，脚本以只读共享方式保持文件句柄，直到子进程退出。确认文件来源后再决定信任哪个摘要。

```powershell
$trustedSha256 = Read-Host '输入随 DLL 提供的可信 SHA-256'
.\examples\test-rcg.ps1 -GraphicsDll .\bin\RCEasyControl.Graphics.dll -ExpectedSha256 $trustedSha256
```

Windows 图形采集可能无法为非活动的隔离桌面提供有效帧尺寸，原图读取可能返回 `0x8000000B`。在允许创建测试窗口的交互会话中，可以显式追加 `-CurrentDesktop` 重试。两种模式都只读取本进程自建的窗口，无需提供 HWND，也不发送用户输入。

## ABI V2

按绝对路径加载已校验的 x64 DLL，限制依赖项搜索范围。在调用线程初始化 WinRT，并保留该初始化直到采集资源清理完毕。解析 `RcgQueryV2`、`RcgReadV2` 和 `RcgCloseV2`，查询时设置 `RcgInfo.bytes` 并检查 `S_OK` 与 `abi == 2`。用 `features` 和相应导出共同判断可选功能。依据 `maxPixels`、`maxSide` 和 `maxTargets` 限制请求和资源用量，具体窗口和路线仍可能受系统限制。

V2 请求的 `frame.bytes` 为 `sizeof(RcgRequest)`。结果与元数据结构先清零，再将 `bytes` 设置为 `sizeof(RcFrameResult)`。Windows x64 的原生布局中，`RcFrameRequest`、`RcgRequest`、`RcFrameResult` 和 `RcgInfo` 分别为 32、56、48 和 24 字节。填写授权目标的 HWND 和 PID。整窗读取将六个几何字段置零。区域读取填写预期源宽高及 `left, top, width, height`，坐标是以未缩放源图左上角为原点的物理像素。预期尺寸变化后应重新采集源图和选取区域。需要原像素时设置 `RcFrameExact`。只有宿主确认经典原生表单及其子控件适用时才设置 `RcFrameClassic`。`RcFrameBurst` 用于同一有效授权内的短时重复读取。

| 能力位 | 入口与用途 |
| --- | --- |
| `RcgScale` (1)、`RcgCrop` (2) | `RcgReadV2` 返回整窗原图、缩放图或指定区域。缩放请求用 `maxSide` 限制输出长边。 |
| `RcgNativeForms` (4) | 已验证的原生表单可请求原生窗口路线。 |
| `RcgCancel` (8)、`RcgPerWindow` (16) | 通过事件撤销读取，按目标关闭采集资源。 |
| `RcgWatch` (32) | `RcgWatchV2` 在调用线程上进行限时、可撤销的预览观察。提供取消事件、最小间隔与持续时长。使用整窗预览请求。 |
| `RcgVisit` (64) | `RcgVisitV2` 将一个平面同步借给回调，便于立即复制为宿主拥有的图像。 |
| `RcgPair` (128) | `RcgPairV2` 接收精确整窗请求，先交付原图。源图长边超过 `maxSide` 时，随后交付同一帧的缩图。 |
| `RcgWatchBox` (256) | `RcgWatchBoxV2` 只回传完整预览中框选的区域。保留原来的像素中心与缩放比例。 |

每个平面的 `width/height` 表示输出尺寸，`sourceWidth/sourceHeight` 表示完整源尺寸。路线号由结果给出。1 是整窗原图，2 是整窗缩放，3 是原生表单，4 是直接采样，5 是区域原图，6 是区域缩放，7 是观察中的预览选区。同帧读取原图为路线 1，缩图为路线 2 或 4。仅靠路线号无法判断授权、时效或内容正确性，宿主仍需检查尺寸、来源和当前状态。

### 框选观察

`RcgWatchBoxV2` 与 `RcgWatchV2` 的回调约定相同。使用初始化了 WinRT 的 MTA 工作线程。传入整窗预览请求，标记仅为 `RcFrameBurst`，请求中的六个区域字段置零，长边 128 到 1440。必须有有效的取消事件。最小交付间隔 33 到 2000 毫秒，持续时长 1 到 600000 毫秒。实际帧率由应用重绘、系统、回调耗时和时间上限共同决定。没有新帧时仍需响应隐私检查。

另传 `RcgPreviewBox`。x64 下 36 字节。填写 `bytes`、之前确认过的源图宽高、完整预览宽高和预览上的选区。这里的 `left, top, width, height` 以**完整预览像素**计，和 `RcgReadV2` 的原图局部请求使用不同坐标系。宽高必须为正，边界超出、预览比例不匹配或源尺寸变化均拒绝。只有返回的矩形数据能交给上层。发现变化后，重新读取窗口和检查控件，再决定下一步。

例如，3840 × 2160 窗口的 1440 × 810 预览共有 4,665,600 字节 BGRA。观察中间 80 × 80 像素，交付给调用方的是 25,600 字节。Windows 仍需完成窗口采集，显存、CPU 时间和耗时都不会按字节数等比例减少。

### 像素所有权与结束顺序

- `RcgReadV2` 返回 `S_OK` 后，调用者拥有自上而下、sRGB 兼容的紧密 BGRA8 像素，行距为 `width * 4`。即使宿主事后检查拒绝使用，也要调用一次 `CoTaskMemFree`。
- `RcgVisitV2` 与 `RcgPairV2` 的平面仅在回调期间有效。验证尺寸与乘法溢出后按 `pitch` 逐行读取，每行只复制 `width * 4` 个字节。保留自己的副本。回调中不要重新进入 RCG。元数据项不携带像素所有权。同帧读取的返回元数据只描述原图，任一平面被拒绝时应丢弃整组结果。
- `RcgWatchV2` 的空平面回调要求宿主重新检查授权及隐私。非空平面也只在回调期间有效。返回 `S_OK` 继续，`S_FALSE` 停止，错误值终止观察。预览画面不能充当后续操作的授权或新鲜度证明。
- 取消事件的有效期覆盖整个调用。撤销时置位事件，丢弃当时尚未交付的结果，等待读取和回调退出，再关闭事件与相应目标资源。`RcgCloseV2(hwnd)` 关闭一个目标，传 `NULL` 关闭所有目标。若 DLL 提供 `RcgShutdownV2`，仅在最后一次清理时调用，之后结束该模块的使用。不要在 `DllMain` 中调用。

### 兼容 V1

已有 V1 客户端可继续解析 `RcFrameReadV1` 和 `RcFrameCloseV1`。V1 传入 `RcFrameRequest`，其 `bytes` 为 `sizeof(RcFrameRequest)`。结果使用相同的 `RcFrameResult` 布局，成功返回的紧密 BGRA8 像素同样由调用者使用 `CoTaskMemFree` 释放。区域、观察、借用与同帧双平面使用 V2 接口。依赖这些语义的功能应依据 V2 能力决定是否启用。

## 授权与适用边界

应用需单独获得用户对特定窗口、用途与时长的授权。调用前、回调期间及发布任何图像前，重新核对窗口与授权对象、进程身份和生命周期、窗口的可见与保护状态，以及可见内容中的敏感控件和嵌入视图。发现状态变化、无法完成检查或收到撤销时，停止观察并丢弃有关像素。保存、上传或把画面交给其他应用时，也应遵守该用途的授权范围。

RCG API 使用公开 Windows 接口，遵循操作系统的会话、权限和受保护内容限制，没有绕过操作系统的机制。最小化、隐藏、受保护及跨桌面窗口可能无法提供帧。窗口被遮挡时的可采集性还取决于目标、图形驱动和系统合成。建议在相应的 Windows 配置和目标窗口上验证。采集接口不提供输入或窗口控制。示例中的本进程检查由固定图案测试支撑，实际宿主必须单独实现授权和隐私判断。

## 计时口径

`setupUs`、`frameUs` 和 `copyUs` 分别报告准备、取帧和读回的阶段用时，单位为微秒。首次建立资源与后续读取应分别计量。同帧接口的返回元数据描述原图，评估整次双平面调用时应另外记录调用墙钟时间。

应用端延迟可从收到读取请求计到经授权的结果可供使用，包含队列等待、前后隐私检查、采集、宿主复制或转换、按需编码与结果交付。跨进程或远程交付时单独记录相应成本。报告应说明起止点、原图与输出尺寸、路线、样本数和冷暖状态。三个 ABI 计时字段无法代替应用端延迟。

## English quick start

From the source root, run `./examples/test-rcg.ps1` with the matching Windows x64 RCG DLL under `bin/`. A DLL supplied separately requires a trusted `-ExpectedSha256` if its digest differs from the application pin. If capture is unavailable on the private desktop, use `-CurrentDesktop` for the same non-activating, self-owned fixture. Initialize WinRT for capture and cleanup, copy borrowed rows using their pitch, and free successful owned reads with `CoTaskMemFree`.
