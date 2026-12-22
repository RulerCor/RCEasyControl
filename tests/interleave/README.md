# RCG V2 混合负载测试

在 Windows x64、PowerShell 7 和 MinGW-w64 x64 下，从工作区根目录运行。脚本默认只编译 C++20。编译和运行产物各自写到本目录的 .build 子目录。

~~~powershell
$test = '.\tests\interleave\Invoke-RcgInterleave.ps1'
& $test

# 桌面采集通道空闲后，填写可信模块的本地绝对路径和预先确认的摘要。
$dll = 'D:\图形 对照\RCEasyControl.Graphics.dll'
$sha256 = Read-Host '输入可信 SHA-256'
& $test -InputDesktop -GraphicsDll $dll -ExpectedSha256 $sha256 -Rounds 5
~~~

可用同一条命令串行比较不同的自编译模块，每次传入对应的绝对路径和固定摘要。被测 DLL 需导出公开 V2 入口，并声明 Scale、Cancel、PerWindow、Watch、Visit、Pair 和至少两个目标。程序在本地固定卷上校验 DLL 的 SHA-256，将只读共享文件句柄保持到卸载，依赖搜索限定在 System32。支持带空格和中文的路径。

## 测试过程

- 两个本进程自绘窗口分别标为 A、B。窗口用 HWND_BOTTOM、WS_EX_NOACTIVATE、WS_EX_TOOLWINDOW 显示，且为禁用窗口。程序检查窗口线程、进程、创建时的对象标记、尺寸、显示状态和输入桌面。它定时重绘自己的色块，逐帧读取两枚窗口色码和十位重绘代号。
- B 持续 Watch，A 每轮同时 Watch 并间歇调用 Visit 和 Pair。每轮先取得 B 的基线读回，再在 A 的首个借用平面内保持约 140 ms，同时唤醒同一 B 工作线程发起读回。成功的 Pair 在两次交付之间主动重绘 A，并比较原图和缩图的代号。
- 每轮覆盖 Visit 拒绝、Pair 缩图拒绝、Pair 原图回调内置位取消，以及 A Watch 的 S_FALSE、拒绝或外部事件取消之一。每次结束后检查 B 的读回和后续 Watch 回调。首轮还检查已取消的 B 读取。试验结束后先等调用退出，再执行逐窗关闭、全局关闭和可选 Shutdown，最后验证两个窗口已销毁。
- -Rounds 支持 4–12 轮，默认 5 轮。正常计划约 20–60 秒，DLL 卡死时只结束本次测试子进程，运行上限约 70 秒。脚本的 -InputDesktop 是唯一运行开关。

## 读结果

| 文件 | 内容 |
| --- | --- |
| interleave.csv | 单调时钟微秒、回调顺序与代号、HRESULT、实际慢回调区间、B 读回是否重叠、结束和清理记录。按 at_us 排序可重建时间线。 |
| summary.csv | 各组样本数 n、最近秩 P95 和最大值。值的单位为微秒。n 为 0 时没有可汇总样本。 |

peer_read_in_hold 只计 B 的调用起点实际落在 A 等待区间内的成功读回。peer_read_delta_from_baseline 是它与同轮基线的差值。peer_return_relative_to_hold_end 为负表示等候结束前已返回。max_peer_watch_gap_crossing_hold 取每次等待期间相交的最长 B Watch 帧间隔，再按场景汇总。Watch 主动停止和拒绝从末次回调计到返回，事件取消从置位请求计到返回。Pair 的取消时间包含首个回调剩余的计划等待。所有延迟均用于观察，没有固定的 P95 或跨窗等待门槛。

退出码 0 表示契约检查通过且五种慢回调场景均有确认重叠的样本。1 表示检查失败。2 表示证据不足或启动参数不完整。124 表示超时。记录只含测试标签、计时、状态和人工图案代号。

在另一台设备上复测时，建议先核对 `interleave.csv` 中的窗口身份、重绘代号和清理结果，再比较相同轮次与相同场景的时延。后台负载、刷新周期和驱动版本都会影响取帧与取消时间。
