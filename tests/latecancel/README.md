# DirectView 取消回归

在 Windows 上使用已安装的 Visual Studio 或 Build Tools Roslyn 编译器。将本目录放在仓库的 `tests` 下，从仓库根目录运行以下命令。也可直接运行任意位置的脚本，并将 `-SourceDirectory` 指向含 `DirectView.cs` 的目录。若 `vswhere` 找不到已安装的 Roslyn，可用 `-CompilerPath` 指向本机的 `csc.exe`。

```powershell
& .\tests\latecancel\Run-DirectViewLateCancelTests.ps1 -SourceDirectory .
```

脚本直接编译指定目录中的 `DirectView.cs` 和本目录的两个 C# 文件。它在脚本目录下创建独立的临时编译目录，运行一次控制台测试程序后清理。编译失败或有用例失败时，脚本返回错误。成功时末行显示 `DirectView cases: 35 passed, 0 failed`。

- **最后一次目标检查取消。** 对精确单平面 `Visit` 及需要缩放的 `Pair`，先让合法回调全部成功并创建冻结的结果候选，再在第二次 `Target.Check()` 内同步取消。每条路径必须携同一个令牌抛出 `OperationCanceledException`，且不能返回位图或向 `TryOriginal` 发布原图。测试保留候选位图的引用，在调用结束后直接查询登记状态。
- **正常对照及其他取消位置。** 验证 `Visit` 返回冻结的单平面，`Pair` 返回冻结预览且可取回独立保存的原图。覆盖调用前、首回调前、全部回调后及 Pair 两次回调之间的取消。
- **非法元数据与回调顺序。** 分别破坏返回元数据的指针、头大小、源宽高、平面宽高及路由，也覆盖借用平面的头大小和行距错误。验证先传预览、重复传原图、源尺寸不一致、缺少预览及额外回调；额外回调与缺少预览还覆盖读取器报告成功的情况。失败路径必须返回 `null` 且不登记原图。

测试执行生产 `TryVisit`、`TryOriginal` 及 Pair 原图的内存复制。窗口目标、读取器、平面校验及位图均为内存替身，范围限于固定的无裁剪精确请求。这组用例不覆盖生产平面校验器、原生 ABI、图形加载、WPF 像素复制、实际窗口行为或性能。取消由调用端同步触发，无需计时、并发或真实采集。
