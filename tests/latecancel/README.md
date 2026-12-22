# 单窗口采集离线回归

在 Windows 上使用已安装的 Visual Studio 或 Build Tools Roslyn 编译器。将本目录放在仓库的 `tests` 下，从仓库根目录运行以下命令。也可将 `-SourceDirectory` 指向独立源码副本。若 `vswhere` 找不到已安装的 Roslyn，可用 `-CompilerPath` 指向本机的 `csc.exe`。

```powershell
& .\tests\latecancel\Run-DirectViewLateCancelTests.ps1 -SourceDirectory .
```

脚本编译生产代码 `DirectView.cs`、`GraphicsBridge.cs`、`CaptureLifetime.cs` 和本目录的两个 C# 文件。脚本目录下的临时编译目录在测试结束后清理。末行报告通过与失败数，编译失败或有用例失败时返回错误。

- **最后一次目标检查取消。** 对精确单平面 `Visit` 及需要缩放的 `Pair`，先让合法回调全部成功并创建冻结的结果候选，再在第二次 `Target.Check()` 内同步取消。每条路径必须携同一个令牌抛出 `OperationCanceledException`，且不能返回位图或向 `TryOriginal` 发布原图。测试保留候选位图的引用，在调用结束后直接查询登记状态。
- **正常对照及其他取消位置。** 验证 `Visit` 返回冻结的单平面，`Pair` 返回冻结预览且可取回独立保存的原图。覆盖调用前、首回调前、全部回调后及 Pair 两次回调之间的取消。
- **非法元数据与回调顺序。** 覆盖指针、尺寸、路由、行距和回调顺序错误，包括读取器在缺少或多交付平面后仍报告成功的情况。宿主须拒绝采集并丢弃暂存的位图和原图。
- **能力与设备失败。** 清洁失败可以切换入口，验证回退前的隐私检查、失败后的重试间隔、保留可用的 `Read` 入口，以及两种实时观察回调签名的启动回退。坏帧、回调拒绝、已交付画面和取消都会阻止实时观察回退。

测试使用生产平面校验、重试策略、借用帧原图复制和观察结果分类。窗口、原生入口和 WPF 位图使用内存替身。原生 DLL 加载、Windows 实际采集和耗时实测需在相应环境另行验证。
