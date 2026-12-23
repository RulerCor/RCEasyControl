# RCG API（RC Graphics API）

RCG API 是 RCEasyControl 在 Windows x64 上读取单个窗口画面的接口。正式安装版和便携版都带有实现这个接口的 `RCEasyControl.Graphics.dll`。公开源码可以独立构建主程序和 `RCEasyControl.Capture.dll`，通过 Windows Graphics Capture 和 Direct3D 11 采集。[从源码构建](build.md)

## 独立 SDK 快速开始

保留源码根目录下的文件结构。`FrameApi.h` 定义 ABI，`examples/RcgWindow.cpp` 和 `examples/test-rcg.ps1` 是原生验证示例，`tests/PrivateRun.cs` 用于默认的隔离桌面和离线测试。示例还需要 Windows 10 2004 或更新版本的 x64 系统、PowerShell 7、VS 2022 或 Build Tools 2022 的 x64 MSVC 与 Windows SDK。隔离桌面启动器另需 Roslyn 和 .NET Framework 4.8。SDK 的接口头文件与示例按 MITNC 非商业许可公开，RCG 加速引擎单独以闭源二进制分发。[接口头文件](../FrameApi.h) · [C++ 示例](../examples/RcgWindow.cpp) · [脚本](../examples/test-rcg.ps1)

从可信发行渠道分别获取图形 DLL 和对应的 SHA-256 清单。在 SDK 根目录运行以下命令。省略 `-GraphicsDll` 时使用 `bin/RCEasyControl.Graphics.dll`。脚本校验摘要后以只读共享方式持有文件句柄，直到子进程退出。在已校验来源的主程序源码包中，默认摘要来自 `GraphicsBridge.cs`。独立 SDK 的默认摘要来自随包的 `graphics.sha256`。你也可通过 `-ExpectedSha256` 指定单独核实的摘要。

```powershell
$trustedSha256 = Read-Host '输入可信发行清单上的 SHA-256'
.\examples\test-rcg.ps1 -GraphicsDll .\bin\RCEasyControl.Graphics.dll -ExpectedSha256 $trustedSha256
```

实际采集示例只读取自己创建的非激活、置底测试窗口。基础检查需要 V2 查询、拥有型读取和关闭入口。裁切和单窗关闭按能力位启用，Pair 还要求相应导出。同帧取消检查还要求 `RcgCancel`。V1 兼容检查要求两个 V1 入口，跳过项会打印说明。系统可能无法为隔离桌面提供正确尺寸，读取可能返回 `0x8000000B`。允许在交互会话创建测试窗口时，可显式加 `-CurrentDesktop`。该模式只需 C++ 工具链；两种模式均使用程序绘制的测试图案。

```powershell
.\examples\test-rcg.ps1 -BuildOnly
.\examples\test-rcg.ps1 -Offline
```

`-BuildOnly` 仅编译 C++ 示例。`-Offline` 通过隔离桌面启动器运行纯内存检查，验证行距、跨度和裁切原点。两种模式均无需图形 DLL。产物位于 `bin/rcg-sdk/`。

### RCEasyControl 1.3.1 的默认选择

应用从应用目录查找 `RCEasyControl.Graphics.dll`，使用应用构建固定的摘要及其加载门槛，包括文件大小、导出、能力和采集尺寸。应用的可用路线还受内部适配策略约束。省略图形 DLL 或启动前设置 `RCEASYCONTROL_CAPTURE=standard` 可使用标准路径。装入 DLL 后应检查应用实际采用的路线，应用加载失败时可回落到标准采集。

官方安装包和便携包默认优先加载 RCG。请求原图和预览遇到明确的能力或设备错误时，按条件从 Pair 切换到 Visit、Read 或同窗标准采集。故障入口或设备暂停尝试 15 秒。观察若在交付首帧前遇到支持的启动故障，面板可以改用定时同窗读取。目标身份变化、访问拒绝、数据异常与取消会中止本次交付。每次重新取帧仍校验窗口和内容保护状态。

1.3.1 在第一次整窗采集时，同时准备图形设备和窗口。一起到达的整窗请求共享设备准备过程。若系统不支持并行初始化，就按原顺序重试。准备设备本身不读取窗口。读取仍使用新的取帧会话，关闭最后一个目标后释放设备。

符合条件的 Windows Forms 窗口可以直接生成缩小的整窗预览。这条新增路线只处理不透明、无系统边框、窗口范围和客户区相同的表单。当前实现把源图限制在长边 2560 像素以内，总像素不超过 2048 × 1152。绘制不完整、超时或超出范围时，改用同一窗口的 Windows Graphics Capture。短期内跳过重复失败的绘制尝试。需要精确像素的点击核对、原图、源图裁剪和持续观察各自保留原路径。

独立宿主按下文协商 ABI 和功能，记录加载错误、缺失导出、能力和实际路线，并自行决定降级路径。标准采集 DLL 对外提供 `Take`、`RcReleaseCapture` 和 `RcShutdownCapture`。

从 1.5.2 起，标准采集 DLL 还提供 `HRESULT WINAPI TakeRegion(HWND, int expectedWidth, int expectedHeight, int left, int top, int width, int height, BYTE** pixels)`。坐标以原图左上角为原点，使用物理像素。入口只在实际帧的尺寸与预期相符时读回选区。返回 `S_OK` 时，像素为自上而下的紧密 BGRA8，调用方以 `CoTaskMemFree` 释放。失败时有效的输出指针清空。窗口尺寸不符返回 `E_BOUNDS`，应先更新选区的坐标基准。宿主在已初始化 WinRT 的调用线程上执行取帧与清理。[标准采集实现](../Capture.cpp)

## 协商能力与准备调用

按绝对路径加载已确认来源且摘要匹配的 x64 DLL，限制依赖项搜索范围。解析 `RcgQueryV2`、`RcgReadV2` 和 `RcgCloseV2`。查询前将 `RcgInfo` 清零并填 `bytes = sizeof(RcgInfo)`。入口返回 `S_OK` 后核对返回的 `bytes` 和 `abi == 2`。每项可选功能都按自己的能力位和所需导出判断。记录实际能力值，交付构建的能力集合和上限可因版本而异。

| 能力位 | 对应功能 |
| --- | --- |
| `RcgScale` (1) | 按请求缩放输出 |
| `RcgCrop` (2) | 按未缩放源图的物理像素选区 |
| `RcgNativeForms` (4) | 宿主已确认适用的经典原生表单 |
| `RcgCancel` (8) | 通过事件撤销采集 |
| `RcgPerWindow` (16) | `RcgCloseV2(hwnd)` 按窗释放 |
| `RcgWatch` (32) | `RcgWatchV2` 整窗预览观察 |
| `RcgVisit` (64) | `RcgVisitV2` 同步借用一个平面 |
| `RcgPair` (128) | `RcgPairV2` 同帧原图和按需缩图 |
| `RcgWatchBox` (256) | `RcgWatchBoxV2` 框选预览观察 |
| `RcgWatchPlane` (512) | `RcgWatchPlaneV2` 整窗或选区观察，附实际字节行距 |
| `RcgScaledForms` (1024) | 允许 `RcgReadV2` 和 `RcgVisitV2` 请求原生表单缩放 |

`RcgInfo.maxSide` 和 `maxPixels` 是查询到的采集尺寸上限，`maxTargets` 是可保留采集资源的目标窗口数上限。宿主应据此限制尺寸和目标数，自行控制并行工作量。`RcgRequest.frame.maxSide` 是本次请求的预览长边参数，按入口的请求范围填写。实际源宽高从帧元数据取得，原图可大于请求中的预览长边。例如示例设置 `maxSide = 192`，仍要求精确读取 383 × 241 的原图。

各结构先清零，再填 `bytes`。V2 请求的大小写入 `frame.bytes = sizeof(RcgRequest)`。结果及输出元数据填 `sizeof(RcFrameResult)`，框选结构填 `sizeof(RcgPreviewBox)`。x64 下 `RcFrameRequest`、`RcgRequest`、`RcFrameResult`、`RcgInfo` 和 `RcgPreviewBox` 依次为 32、56、48、24 和 36 字节。使用授权窗口的 HWND 及其 PID。

| 入口 | 几何与标记 | 长边、能力和取消 |
| --- | --- | --- |
| `RcgReadV2` | 整窗的六个几何字段全部置零。选区填写源图预期宽高和矩形。要求原像素时设 `RcFrameExact`。 | 选区需 `RcgCrop`，缩放需 `RcgScale`。预览按入口支持的长边设置 `maxSide`。支持取消时提供事件。 |
| `RcgVisitV2` | 同样用 `RcgRequest` 选择整窗或源像素区域。 | 需要 `RcgVisit` 和对应导出，区域或缩放同样检查相应能力。支持取消时提供事件。 |
| `RcgPairV2` | 六个几何字段全部置零，使用 `RcFrameExact`。 | 需要 `RcgPair` 和对应导出。长边 128–1440。支持取消时提供事件。始终先交付原图，源图长边超过阈值时再交付同一帧的缩图。 |
| `RcgWatchV2` | 六个几何字段全部置零，标记仅设 `RcFrameBurst`。 | 需要 `RcgWatch` 和对应导出。长边 128–1440，必须传入有效取消事件。 |
| `RcgWatchBoxV2` | 同样是整窗预览请求，另传 `RcgPreviewBox`。 | 需要 `RcgWatchBox` 和对应导出。长边 128–1440，必须传入有效取消事件。 |
| `RcgWatchPlaneV2` | 同样填整窗请求。第二个参数为 `nullptr` 时观察整幅预览，传入框选结构时观察该选区。框选沿用 WatchBox 的尺寸和边界规则。 | 需要 `RcgWatchPlane`（512）和对应导出。长边 128–1440，必须传入有效取消事件。 |

单帧读取时，即使取原图也应提供有效的 `maxSide`（128 至 16384）。需要缩小的平面以最长边 L 为分母，每轴长度 d 的输出为 `max(1, (d * maxSide + L / 2) / L)`，全部为正整数除法。2112×187 在长边 1440 时得到 1440×128。构造后续框选时，以接口实际返回的尺寸为准。

单帧读取中，只有宿主确认经典原生表单及其子控件适用，并确认 `RcgNativeForms` 可用时才使用 `RcFrameClassic`。`RcFrameBurst` 用于同一有效授权的短时重复读取。上表给出示例使用的请求写法。对额外标记组合和读取入口的其他长边值，应核对 DLL 提供方公布的该入口约束。

### 可选的表单预览缩放

先用 `RcgQueryV2` 确认 `RcgNativeForms`、`RcgScale` 和 `RcgScaledForms`。宿主核对表单和子控件后，才能为整窗预览同时设置 `RcFrameClassic | RcFrameScaleForm`。仅支持 V2 的 Read 和 Visit，预览长边范围为 128 到 1440。缩小时可以收到路线 8、2 或 4。源图已经足够小时，仍返回路线 3 或 1。新能力缺失时省略 `RcFrameScaleForm` 即可。结构长度、已有导出与 V1 的合同均保持不变。

`RcFrameScaleForm` 不得用于 `RcFrameExact`、区域读取、Pair、Watch 系列和 V1。不要将任何预览路线的坐标直接用作点击凭据。按原图尺寸还原坐标，再核对目标窗口与最新原图。

### 坐标与结果

Read 和 Visit 的区域以未缩放源图左上角为原点，使用物理像素。填写正的预期源宽高及区域宽高。用减法或更宽整数检查 `left + width` 和 `top + height` 的边界，避免溢出。源图大小变化后重新取得坐标基准。控件逻辑坐标、屏幕坐标和图像显示坐标都要先转换到请求所需的像素网格。

WatchBox 的矩形使用完整预览的像素坐标。先用同一 HWND、授权会话、预览长边和预览采样路线取得完整 Watch 预览，保存实际源宽高、实际预览宽高和路线。将其宽高分别填入 `RcgPreviewBox.sourceWidth/sourceHeight` 和 `previewWidth/previewHeight`，再设置该预览上的框选矩形。框选沿用完整预览的采样网格，回传路线 7、矩形大小和完整源图尺寸。源图、预览尺寸或路线基准变化后，重新取得完整预览，再生成选区。

每个平面的 `width/height` 是交付尺寸，`sourceWidth/sourceHeight` 是完整源尺寸。路由 1 为整窗原图，2 为整窗缩放，3 为原生表单，4 为直接采样，5 为区域原图，6 为区域缩放，7 为框选预览，8 为原生表单缩放。按所选入口校验路线与尺寸。Pair 第一个平面是路线 1，缩图是路线 2 或 4。WatchBox 必须是路线 7，输出宽高与选区一致。

3840 × 2160 源图的 1440 × 810 完整预览含 4,665,600 字节 BGRA8。80 × 80 框选交付 25,600 字节像素。系统仍采集整窗，读回字节数、实际显存、CPU 和延迟要分别测量。

## 所有权、回调与提交

| 入口 | 格式与行距 | 所有权和有效期 |
| --- | --- | --- |
| Read V1 / V2 | 自上而下、sRGB 兼容的紧密 BGRA8，`width * 4` 字节每行 | 只有入口返回 `S_OK` 时转移像素所有权。无论宿主最终是否接受，均调用一次 `CoTaskMemFree`。输出结构大小有效时，失败结果保留 `bytes`，其余字段清零。 |
| Visit / Pair | 自上而下 BGRA8，回调 `(plane, pitch, context)`。每行读 `width * 4` 字节，下一行按字节 `pitch` 前进。 | 结构及像素均借用到本次同步回调返回。逐行复制到宿主缓冲区。输出元数据的 `pixels` 应为空。 |
| Watch / WatchBox | 自上而下、sRGB 兼容的紧密 BGRA8，回调 `(plane, context)`。非空平面的行距为 `width * 4`。 | 结构及像素均借用到本次回调返回。空平面要求重新检查授权与隐私。非空平面须在回调内完成校验与复制。 |
| WatchPlane | 回调 `(plane, pitch, context)`。非空平面为自上而下的 BGRA8。每行仅前 `width * 4` 字节有效。 | 结构与像素仅在回调中有效。收到 `(nullptr, 0, context)` 要复核授权与隐私。 |

先核对返回结构大小，再验证指针、输出尺寸、完整源尺寸及路线。为声明为紧密的数据检查 `rowBytes = width * 4` 和 `rowBytes * height`。显式行距须至少为 `rowBytes`，同时检查 `(height - 1) * pitch + rowBytes` 的源跨度与目标分配大小。使用受检算术及宿主尺寸上限。Read 应单独记录入口是否转移了所有权，然后进行宿主校验。遇到失败结果带非空指针时记录模块违约，按失败处理，保持按成功返回取得所有权的规则。

| 回调 | 回调返回值 | 对入口结果的处理 |
| --- | --- | --- |
| Visit / Pair | 仅 `S_OK` 表示接受当前平面。`S_FALSE` 或负 HRESULT 拒绝。 | 等入口返回 `S_OK`，确认回调数、各平面路线和尺寸与请求相符，以及输出元数据与已暂存平面一致，才有资格提交。Pair 输出元数据只描述原图。 |
| Watch / WatchBox / WatchPlane | `S_OK` 继续，`S_FALSE` 正常停止，负 HRESULT 终止并报告错误。 | 每帧在授权有效时发布。入口返回后记录实际 HRESULT，结合取消事件和宿主记录的停止原因判断结局。 |

Visit 暂存一个副本。Pair 暂存一组副本，按原图尺寸决定期望有一个还是两个平面。任一回调拒绝、两次回调之间发生撤销、元数据不符或最终检查失败，均丢弃整组。入口成功后在提交点复核授权代次、窗口身份、隐私和取消，以一组为单位发布。示例在原图回调中驱动测试窗口重绘，再核对缩图仍来自原图那一帧。正式宿主应让借用回调尽快返回。

Watch 在调用线程上阻塞执行。每次发布与下游消费均检查当前授权代次。撤销时先封住该代次发布并清除仍在队列里的帧，再置位取消事件。把“代次仍有效”和“提交到队列”放在同一同步边界内，防止撤销与发布交错。观察帧只适用于授权内的预览。需要依据像素采取操作时，另行检查当前有效授权并复核当下的目标画面。

回调避免重入 RCG。异常应在回调内转成负 HRESULT，例如 `E_FAIL`。托管代码使用与头文件匹配的两种委托签名，保持委托、上下文及其 `GCHandle`、取消事件和原生句柄有效到入口返回。若通过 `SafeHandle` 传裸句柄，覆盖整个调用持有安全引用。复制后仅将宿主自有数据交给其他线程。

### 带行距的持续观察

`RcgWatchPlaneV2` 交付借用的像素指针及实际字节行距。宿主可按行距直接逐行复制到自己的缓冲区。核对尺寸和行距后，使用 `(height - 1) * pitch + width * 4` 作为可读跨度。不要读取每行末尾的填充，也不要把指针带出回调。最后一行之后没有可用字节的保证。长时间识别、编码或网络发送请交给单独的工作线程，限制待处理帧数并丢弃过期帧。

RCEasyControl 会同时检查能力位和入口。旧的两参数观察回调与新的三参数回调不能互换。即使采用三参数签名，观察仍按 `S_FALSE` 结束。Visit 和 Pair 遇到同一返回值时会拒绝结果。驱动可能为同一尺寸返回不同的行距，每次都要核对。

### Watch / WatchBox 调用时序示例

这两种入口及 `RcgWatchPlaneV2` 均接收 33–2000 毫秒的最小间隔和 1–600000 毫秒的持续时长。示例中的 `event` 为手动重置事件，在该授权的调用退出前保持有效。实际帧率受应用重绘、系统调度、回调耗时和时间上限影响。即使没有新帧，空平面回调也要执行授权和隐私检查。以下伪代码中的发布、撤销和队列属于宿主逻辑。先在 WinRT MTA 工作线程上为这个目标执行整窗 Watch，取得框选所需的完整预览基准，再开始下一次观察。

```text
request = { frame: { bytes: sizeof(RcgRequest), flags: RcFrameBurst,
                    window: hwnd, process: pid, maxSide: 720, cancelled: event },
            expectedWidth: 0, expectedHeight: 0, left: 0, top: 0, width: 0, height: 0 }

previewCallback(plane, context):
    try:
        if event is signaled or authorization/privacy check fails:
            invalidate grant, purge its queued frames and signal event
            return S_FALSE
        if plane is null:
            return S_OK
        validate plane and copy width * 4 bytes per row
        if publish under current grant fails:
            return S_FALSE
        return S_OK
    catch:
        return E_FAIL

hr = RcgWatchV2(&request, 100, 2000, previewCallback, context)
# Next call, after validating an accepted full-preview baseline and the box:
box = { sizeof(RcgPreviewBox), sourceWidth, sourceHeight, previewWidth, previewHeight,
        left, top, width, height }
hr = RcgWatchBoxV2(&request, &box, 100, 2000, previewCallback, context)
```

框选调用开始前再次检查同一授权和坐标基准有效，回调按当前入口检查相应路线和尺寸。每次入口返回后，先处理该次结果和授权状态，再决定是否启动下一次调用。

### 兼容诊断

下表列出宿主可以记录和归类的返回值。保留原始 HRESULT、入口、请求尺寸和取消状态，便于排查实际构建的行为。

| HRESULT | 排查方向 |
| --- | --- |
| `0x80070005` | 访问受限或目标已失效。核对 HWND、PID、授权及保护状态。 |
| `0x8000000B` | 区域或观察的尺寸基准失效，或当前桌面无法提供有效尺寸。重新确认源图和预览尺寸。 |
| `0x800700AA` | 同窗观察忙。等待已有观察退出后再发起。 |
| `E_INVALIDARG` (`0x80070057`) | 核对结构大小、标记、几何、长边、间隔、时长和必填参数。 |

对其余参数有效的调用，调用前已置位的取消事件使 Read V1/V2、Visit、Pair、Watch、WatchBox 和 WatchPlane 返回失败，无平面或回调交付，观察入口的空平面隐私回调也为零。自动重置事件的一次信号只供一次等待消费。需要同时取消多个调用时，使用手动重置事件或分别设置各调用的事件。

宿主已置位取消事件或撤销授权时，走取消分支并丢弃待提交结果，即使入口刚返回成功。取消归类依据事件与当前授权状态，公开 ABI 未为所有取消路径规定单一 HRESULT。若宿主在关闭流程中检测到状态异常且无法确认授权，保持该窗口入口关闭。`RcgCloseV2` 和 `RcgShutdownV2` 均为 `void`。

## WinRT 线程与卸载

每个执行采集或清理的工作线程都初始化 WinRT。示例用 `RoInitialize(RO_INIT_MULTITHREADED)`。返回 `S_OK` 或 `S_FALSE` 均需在同一线程配对调用 `RoUninitialize`，并等该线程的调用与资源清理完成。遇到 `RPC_E_CHANGED_MODE` 等失败时，在已按要求初始化的工作线程上运行。`DllMain` 之外完成初始化、采集、清理和卸载。

对同一 HWND，宿主可串行调度读取和观察，先等当前调用退出，再开始下一次采集。这样宿主无需依赖两类调用重叠时的行为。等待回调或调用返回时，释放回调需要的宿主锁。同窗关闭与该窗采集之间要有同步屏障。多个目标可分别调度，统一计入目标资源上限，并共享模块卸载屏障。

```text
撤销单窗
  关闭该授权的新调用入口 → 撤销代次并清空队列 → 置位事件
  → 等该窗的采集与回调返回 → 释放该授权的事件
  → 有按窗能力时 RcgCloseV2(hwnd) → 完成关闭后才接受新授权

卸载模块
  关闭模块所有入口 → 撤销各目标并置位事件
  → 等 Read、Visit、Pair、Watch、WatchBox、WatchPlane 和已开始的按窗 Close 返回
  → 释放调用用完的事件 → RcgCloseV2(NULL)
  → 若有 RcgShutdownV2 则调用并等待返回 → FreeLibrary
```

事件有效期覆盖所有使用它的调用。宿主没有按窗关闭能力时，将资源回收交给最终的全局关闭。执行最终清理的线程也保留 WinRT 初始化，直到清理和卸载完成。宿主可以为界面等待设置时间上限，后台仍须保有模块、函数入口和相关资源，直至清理完成。

### 兼容 V1

V1 使用 `RcFrameReadV1` 和 `RcFrameCloseV1`。请求为 `RcFrameRequest`，`bytes = sizeof(RcFrameRequest)`，结果仍是 `RcFrameResult`。成功读取的像素照常用 `CoTaskMemFree` 释放。区域、观察、借用与同帧双平面通过 V2 协商。

## 授权与计时

宿主需获得用户对特定窗口、用途和时长的授权。调用前、回调期间和提交前核对窗口身份、进程生命周期、可见性、内容保护、敏感控件及嵌入视图。在无法确认状态或收到撤销时停止交付。保存、上传或交给其他程序时仍遵循该用途的授权。示例只校验已知的本进程测试窗口，生产宿主需要自己的授权与隐私判断。

RCG 遵循 Windows 的会话、权限和受保护内容限制。最小化、隐藏、受保护或跨桌面窗口可能无法提供帧。遮挡场景取决于目标窗口和系统合成。接口用于采集。

`setupUs`、`frameUs` 和 `copyUs` 分别报告 ABI 准备、取帧和像素读回的微秒数。Read 的 `copyUs` 包含把像素拷入返回缓冲区的时间。系统图形采集的 Visit 和 Pair 还包含同步宿主回调时间。表单路线 3 和 8 在回调前完成计时。Watch 与 WatchBox 包含紧密排布，WatchPlane 计至映射就绪，三种观察均不计入后续的宿主回调。Pair 入口返回的是原图元数据，测整次调用或第二平面时另行记录相应观测值。测量首个样本时交代进程和模块何时就绪，以及区间是否包括采集资源建立。读窗到内存中预览 JPEG 的墙钟时间应注明起止点，按需要另计队列、隐私检查、宿主复制、编码、进程通信与交付。观察数据可分别报告接受帧的 ABI `copyUs`、重绘消息返回到宿主回调入口以及到独立复核完成的墙钟时间。记录构建、DLL 摘要、实际路线、输出尺寸和样本数，双平面验收则分别核对两张图。

## English quick start

For whole-window previews only, V2 Read and Visit can opt in to scaled Windows Forms by setting `RcFrameClassic | RcFrameScaleForm` after checking the form and negotiating `RcgNativeForms | RcgScale | RcgScaledForms`. Pass a maximum edge of 128–1440. The optional route 8 uses the same output dimensions as route 2. Keep the new flag clear for exact pixels, regions, Pair, Watch and V1.

In PowerShell 7, build with `./examples/test-rcg.ps1 -BuildOnly` or run the isolated in-memory checks with `-Offline`. For capture, supply the x64 graphics DLL and its independently trusted `-ExpectedSha256`. Enable features using both the V2 capability bits and the required exports. Read V1/V2 transfers tightly packed BGRA8 pixels only on `S_OK`. Release those pixels once with `CoTaskMemFree`. Visit/Pair borrow rows with an explicit pitch and accept a plane only on callback `S_OK`. Commit Pair as a group after successful return and final host checks. Watch/WatchBox borrow tightly packed rows for the callback, use null planes for privacy checks, and use callback `S_FALSE` for a normal stop. WatchPlane uses the observation contract with an explicit byte pitch. A null box requests a full preview. Validate non-null rows on every callback. Initialize WinRT on capture and cleanup threads, cancel and drain all work including per-window closes, and wait for final cleanup before unloading.
