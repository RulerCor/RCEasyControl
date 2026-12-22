# 离线语音包修复回归

在 Windows 本机固定 NTFS 盘上运行。需要项目使用的 Visual Studio 2022 或 Build Tools 2022、.NET Framework 4.8 和 Windows 自带的 `tar.exe`。准备与当前 `VoiceSources` 固定长度和 SHA-256 一致的两份完整官方归档，按运行库、模型的顺序传入。建议预留 1 GiB 临时磁盘空间。

在本文件所在目录打开 PowerShell，将示例变量替换成实际路径。

```powershell
$source = '待测源码根目录'
$runtime = '官方运行库归档路径'
$model = '官方模型归档路径'

# 只编译
.\Invoke-VoiceOfflineRepairChecks.ps1 -SourceRoot $source -CompileOnly

# 编译并串行运行
.\Invoke-VoiceOfflineRepairChecks.ps1 -SourceRoot $source -RuntimeArchive $runtime -ModelArchive $model

# 复用只编译输出的路径，直接运行
& '编译输出的 VoiceOfflineRepairChecks.exe 路径' $runtime $model
```

编译使用两个语音包模块、提供公共下载设置的 UpdateFeed.cs 和测试入口。运行时只读取本地归档，无需联网。每次编译在脚本旁创建独立输出目录，运行时在 exe 旁创建独立夹具目录。测试进程把 `TEMP` 和 `TMP` 指向夹具内的暂存目录，退出时恢复并清理夹具。归档以只读方式打开，测试仅修改临时安装副本。各项分别打印 `RUN` 和 `PASS`，失败时返回非零退出码。

- 从两份官方归档安装并校验健康包，验证健康包拒绝生成修复计划。
- 翻转真实包内文件的一个字节，验证修复预检识别等长损坏。模拟确认后选择拒绝，只执行预检并检查磁盘状态。再次改动文件后，提交旧计划应在导入前被拒绝。
- 以真实模型归档的截短副本模拟不完整导入。验证损坏包与已有备份仍在原位，随后使用同一计划重试。
- 在官方双归档解包期间取消，再用双归档安装生成的 ZIP 验证旧包实际改名之后取消的自动回滚。每次都检查暂存清理、备份列表和原包逐文件 SHA-256。
- 使用完整双归档完成替换，验证新包通过校验，返回的损坏备份逐文件保持原样，先前保留的完整备份仍可发现。
- 按手动恢复步骤保留当前目录，再把发现的完整官方包备份改回主目录，复核还原包、留存包与剩余备份。

测试沿用现有控制台检查方式，通过反射把生产预检指向显式临时路径。确认弹窗、语音引擎、麦克风和语音识别留给独立验收。
