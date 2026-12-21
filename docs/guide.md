# 使用指南 · User guide

[简体中文](#先试一个任务) · [English](#english) · [MCP](mcp.md) · [性能 / Performance](performance.md)

## 先试一个任务

打开程序，点 **试跑离线示例**。会出现独立的「行程查询」窗口。示例在这里实际填写并点击，再检查有没有出现「已查询 上海」。行程数据是演示内容，不会订票。要单独打开空白练习窗，可以运行 `RCEasyControl.exe --practice`。

保留练习窗，在「本地指令」中用下面三行替换示例。先按 Ctrl + Enter 演练，再取消「仅演练」并重新运行，核对目标和每个动作。你可以用其他窗口遮住练习窗来试一试。

```text
在「目的地」输入 苏州
点击 查询
等待出现 已查询 苏州
```

- **演练**检查当前页面，不写入、不点击，也不会等一个尚未出现的页面。**模型任务的演练会请求模型规划下一步**，需要确认数据接收方。
- **实际运行**会重新读取并核对目标。满足条件的 2–12 个不同低风险后台控件可以一次确认。可在设置中关闭。富文本、单选项、坐标和辅助功能需要分开确认。一次确认不保证所有步骤都成功。
- **等到结果**比固定暂停更可靠。「点击」说明应用收到了操作请求。「核对」或「等待出现」可进一步验证画面或控件里出现了指定内容。重复查询相同内容时，旧结果也可能匹配，请选取能区分新旧的结果。
- **停止**可点停止按钮，或在任务进行中连按两次 Esc。它会阻止后续步骤。若看到「结果未核实」，先读取窗口，检查前一步是否已经生效，避免重复提交。

## 选窗和后台操作

在列表里选窗口，也可以按住准星拖到窗口上松开。选择后按 Ctrl + R。Ctrl + F 可筛选控件名称和编号。双击控件行或按 Enter 插入对应指令，填写内容后再运行。列表里没看到刚打开的窗口时先点「刷新」。

**仅后台操作**是默认设置。能直接处理的标准输入框、按钮、复选框和部分单选按钮可以被其他窗口挡住。请保持目标窗口还原或最大化，留在显示器范围内。应用仍可能自己显示对话框或切到前台。检测到这种变化时会暂停后续操作。

**兼容性**取决于应用如何提供控件。如果提示需要辅助功能，可以取消「仅后台操作」再演练。Windows UI Automation 可操作一些浏览器和 WPF 控件、滑块与可滚动区域，可能改变焦点。最小化窗口、锁屏、安全桌面、更高权限窗口、独占游戏和某些自绘界面不适合这种操作。程序以当前用户身份运行，不提升权限。

**持续观察**只在本机读取，最长十分钟。内容稳定时会放慢，任务面板最小化时暂停。它不自动执行操作，也不把变化提交给模型。

## 语音和快捷操作

按住 **F8** 说「把目的地填成上海，点一下查询，等到出现已查询上海」。听写期间可查看输入电平、时长和转写。能明确拆分时还会预览动作类型。部分识别器不提供电平。松开后才生成可编辑草稿。切换窗口会结束 F8 听写。按 Esc 放弃本次录音。你也可以直接输入口语，选中一段或保留空选区，按 **Ctrl + J** 整理，再按一次可还原原话。

- 单击「听写」适合一句话，可以再点一次结束。增强模式会在一句话后约 2.8 秒的停顿处尝试断句。长停顿可能截掉后半句。多步或有更正时请按住 F8 直到说完，最长两分钟。
- 说「找窗口 记事本」或「找任务 每日查询」打开本机匹配列表。选择窗口后仍需单独读取。任务会先打开预览。
- 打开「按住 F8 说完后直接核对后台操作」后，先读取目标并清空草稿。仅在当前活动任务、仅后台、本地指令且目标明确时，松开后才会直接演练或打开核对。改变窗口内容前仍需点击允许。
- 在设置里启用 **Ctrl + Alt + 空格** 后，可以在其他应用里按住该组合键。非激活提示条只显示状态和电平，草稿留在所绑定的任务中。这个入口不会自己执行操作或打开搜索。全局快捷键与 F8 快速核对都只对当前任务窗有效。
- 多个任务共用一个听写通道。可以在一个任务里说话，同时让其他窗口继续跑任务。使用安静的输入设备，尤其留意同音词、英文产品名、数字、否定和长停顿。自动整理可能出错。

### 安装增强语音

默认使用 Windows 桌面语音识别器，可按需添加相应语言。需要中英文混说时，进入「设置 → 在线安装」，程序直接向上游请求以下两个原包，共 142,375,993 字节。也可以自行下载，在「离线导入」对话框按住 Ctrl 同时选择这两个原始 `.tar.bz2`，无需解压。选择「中英混合 · 本机增强」并保存设置。

| 原包 / Asset | SHA-256 |
| --- | --- |
| [Windows x64 · sherpa-onnx v2.0.4](https://github.com/k2-fsa/sherpa-onnx/releases/download/v2.0.4/sherpa-onnx-v2.0.4-win-x64-shared-MT-Release-no-tts-lib.tar.bz2) | `cb82aa455d4058ab68b64ba0db79f35aabc407c93b679608116555ea1b6a18ae` |
| [X-ASR zh-en · int8 · 2026-06-05](https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-x-asr-160ms-streaming-zipformer-transducer-zh-en-punct-int8-2026-06-05.tar.bz2) | `8a6fca056e1a342546edd78be4d50274e2c01898e7b8ae8fc336f6410319c399` |

导入需要系统自带的 `tar.exe` 与足够的本地临时空间。建议留出 1 GB 可用空间。程序核对归档和七个实际使用文件的 SHA-256。在线下载支持本次安装内的分段续传，取消后会清理暂存。若网络受限，可在能访问官方下载站的环境下载原包。更换组件前关闭其他正在使用增强语音的窗口。

安装好以后可断网听写。首次加载或空闲一分钟释放模型后，再次使用会有启动开销。启用增强语音后打开主窗、保存设置或移入听写按钮会预热模型，**只有主动开始听写才开启麦克风**。语音在本机识别，程序不保存录音文件。选择模型模式并授权发送后，草稿文字才会发给相应服务。

可选组件适用各自的条款。参阅 [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx/blob/v2.0.4/LICENSE)、[ONNX Runtime](https://github.com/microsoft/onnxruntime/blob/v1.28.2/LICENSE)、[第三方声明](https://github.com/microsoft/onnxruntime/blob/v1.28.2/ThirdPartyNotices.txt) 和 [X-ASR 模型卡](https://huggingface.co/GilgameshWind/X-ASR-zh-en)。发行包不包含这些模型与运行库。

## 本地指令

每行一条，最多 32 条，整段最多 8,000 个字符。名称要能唯一定位。编号取自当前控件列表，页面变化后要重新读取。口述「第四个输入框」会整理为编号 #4，执行前检查 #4 是否就是目标。

| 示例 | 作用 |
| --- | --- |
| `输入 上海` | 在只有一个匹配输入框时替换内容 |
| `在「目的地」输入 上海` 或 `在 #4 输入 上海` | 按名称或编号填写，整字段替换，最多 2,000 个字符 |
| `点击 查询`、`切换 只看直达`、`选择 #7` | 点击、切换或选择。切换会反转当前状态 |
| `调节 #5 60`、`滚动到 #6 75%` | 按控件范围设置数值或设置纵向滚动百分比，需辅助功能 |
| `核对 已查询` | 立即检查是否存在这段文字 |
| `等待出现 已查询 苏州`、`等待消失 加载中` | 等待最多约 6 秒，控件列表不完整时不能确认消失 |
| `暂停 250` | 暂停 250 毫秒，每条最多 10 秒，累计最多 30 秒 |
| `点击 @120,80`、`双击 @180,140` | 在最近的预览图像上点选位置 |
| `滚动 @200,180 -2` | 向下滚动两格，每次 1–10 格，正值向上 |
| `拖动 @50,70 到 @160,110` | 在同一控件内拖动 |

**填写会替换整段内容**，富文本可能丢失格式。先用无关紧要的样本练习。

需要画面时，勾选「附带画面」后重新读取。开启「文字识别」需要 Windows OCR 语言包。「画面操作」要单独开启，单击预览可插入图像坐标，以预览图左上角为原点。每次操作前会标出位置并复查窗口和像素。如果内容改变，重新读取和选择。并非每个程序都接受定向消息。

## 多任务和设置

按 Ctrl + N 新建任务，或从「并行任务」复用草稿。最多 6 个任务窗。同一实例内不同目标可并发，同一目标的执行任务会排队。每个窗口单独选目标、演练和确认。任务列表可以跳转或停止单个任务。紧凑模式保留输入和运行，点展开可恢复完整控件列表。

Ctrl + S 保存任务，最多 40 项。任务库保留内容与执行方式，不保存窗口授权或截图。载入会替换当前草稿并切回演练。Ctrl + K 查找任务、窗口和常用功能，方向键选择，Enter 打开。Ctrl + L 直接打开目标列表。

**模型任务**需要完整的 HTTPS 接口地址和模型名，回环地址也可使用 HTTP。默认 Chat Completions，还可选择 Responses。不能在 URL 里放账号、查询参数或片段。默认 12 轮，可设为 1–32 轮。请先检查服务地址。任务文字、操作摘要、控件名称以及允许的图像和 OCR 文字可能发到该服务。模型请求动作后会在本机核对，模型报告完成时请检查结果。MCP 模式由客户端决定模型，无需在这里填写。点标题栏的 **接入 Codex → 检查接入状态**，核对路径后选择「连接此副本」。重启 Codex 或开启新的 CLI 会话。详情见 [接入指南](mcp.md)。

本机设置和任务库放在 `%LOCALAPPDATA%\RCEasyControl`，使用当前账户的 Windows 数据保护机制加密，含备份。密钥需单独选择保留。没有保存模型设置时，可从进程环境读取 `RCEASYCONTROL_URL`、`RCEASYCONTROL_MODEL`、`RCEASYCONTROL_KEY` 和 `RCEASYCONTROL_RESPONSES`。请勿将真实密钥写入公开脚本。增强语音位于同目录的 `Voice\zh-en-1`。卸载会保留这些用户数据，便携版也使用该目录。

### 出现问题时

- **窗口找不到或读取失败**　确认窗口没有最小化，关闭密码页面，刷新列表。某些应用需要先在自身设置里启用辅助功能。
- **没有画面**　先关闭图像、OCR 和画面操作，仅用控件。受保护页面、画面超出显示器范围或权限限制会使采集失败。
- **想切回标准图形路径**　在 PowerShell 中设置 `$env:RCEASYCONTROL_CAPTURE = 'standard'` 后从该终端重新启动。关闭该终端后，从开始菜单启动默认自动选择。
- **没有声音或误听**　检查系统默认录音设备、Windows 中桌面应用的麦克风权限和识别语言。先说短句，或改用增强语音。
- **应用很少发送控件通知**　在启动终端设置 `$env:RCEASYCONTROL_WAIT = 'poll'` 后启动，改用定时复查。

## English

### Try the practice window

Click **试跑离线示例** to run a real fill, click and verification on a separate practice form. It uses fictional travel data offline. You can also open a blank form with `RCEasyControl.exe --practice`. Keep it restored. Select the draft text and replace it with the three lines from [the first example](#先试一个任务). The form uses Chinese labels even if you use English instructions.

```text
set 「目的地」 Suzhou
click 查询
wait for 已查询 Suzhou
```

Rehearse with **仅演练** checked. The local rehearsal inspects the current page without changing it or waiting for another page. In model mode a rehearsal still asks your chosen service for a plan after consent. Uncheck the option and run again to review and approve actual operations. A single review can cover 2–12 distinct low-risk direct controls. Rich text, radio buttons, image coordinates and accessibility actions require individual review.

Keep an eye on the result. A request can be delivered without the target completing its work. Use a distinctive result string and avoid a success message already visible before the task. **Press Esc twice** to stop future steps while a task is active. Inspect the target before retrying an interrupted operation, especially if the receipt is uncertain. Earlier steps may already have taken effect.

### Find and read a window

Drag the crosshair onto a window or press **Ctrl + L** to open the list. Refresh the list for newly opened apps. **Ctrl + R** reads the window, **Ctrl + F** filters the controls. Double-click a control or press Enter to insert a step. Edit any placeholder before you run it. **持续观察** watches locally for up to ten minutes. It backs off when content is stable and pauses while the panel is minimized. It performs no actions and sends no updates to a model.

Background-only mode (**仅后台操作**) is on by default. It can direct messages to supported text fields, buttons, checkboxes and some radio groups, even behind other windows. A target can open a dialog or activate itself. Later steps pause if the target comes to the foreground during an action. Turn off background-only mode to allow Windows accessibility patterns on some WPF, browser, slider or scroll controls. This may change focus.

Keep the target on a monitor and restored or maximized. Minimized or protected windows, secure desktops, password pages, elevated apps, exclusive games and some custom surfaces limit automation. The program runs with the current user's permissions.

### Dictate and review

1. Use an installed Windows desktop speech recognizer or add enhanced bilingual recognition in **设置 → 在线安装**. It downloads 142,375,993 bytes directly from upstream. For offline import select **离线导入** and choose [both original archives](#安装增强语音) together. Keep them compressed. Select **中英混合 · 本机增强** and save. The optional components carry their upstream terms.
2. Hold **F8** while speaking. Watch the input level, timer and provisional text. In local mode short phrases can show a provisional list of steps. Partial recognition never changes a target. Release the key to fill the editable draft, or press Esc to cancel. Switching away from the panel ends F8 recording. A held recording lasts at most two minutes.
3. For a short phrase, click **听写** and let a pause finish it, or click again. In enhanced mode a pause of roughly 2.8 seconds may end the phrase before a correction. Keep holding F8 across pauses. Check names, numbers, language changes and negation. Some system recognizers do not report audio levels.
4. In **本地指令** mode try “set Destination to Shanghai, then click Query, then wait for Ready” on a form with those exact labels. Use **Ctrl + J** to convert selected or typed speech into steps and again to restore the original. “Find window Notepad” or “find task Daily” opens matching entries for selection.
5. The optional F8 review shortcut needs a fresh, empty draft, a previously read target, background-only mode and unambiguous local controls. Release to rehearse or open the approval sheet. Actual changes always require approval. Enable **Ctrl + Alt + Space** for dictation from other apps. This global shortcut only writes a draft in its panel. The floating bar shows state and level without exposing the transcript. Both shortcuts are opt-in for the current panel.

The enhanced engine verifies both archives and seven installed files. Allow about 1 GB of free space for staging. Import uses the system copy of `tar.exe`. Online retries reuse ranges within one installation. Cancellation clears temporary files. Close other instances using enhanced dictation before reinstalling. The engine warms on panel startup, when saving its settings and on hover. The microphone opens only on request. The engine is released after about a minute of inactivity. Recognition runs locally and does not write recordings to disk. If dictation fails, check the default recording device, Windows desktop microphone permission and recognition language.

### Commands and tasks

Enter one instruction per line, up to 32 instructions and 8,000 characters per task. Labels must resolve uniquely. Numeric IDs refer to the current observation. Re-read after a page change. An ordinal such as “fourth input” produces **#4**. Verify that this is the correct row.

| Command | Behavior |
| --- | --- |
| `输入 上海`, `在「目的地」输入 上海`, `在 #4 输入 上海` | Replace the entire field, up to 2,000 characters. Rich text formatting may be lost |
| `点击 查询`, `切换 只看直达`, `选择 #7` | Press, toggle or select. A toggle reverses current state |
| `调节 #5 60`, `滚动到 #6 75%` | Set a value or a vertical scroll percentage via accessibility |
| `核对 已查询`, `等待出现 已查询 苏州`, `等待消失 加载中` | Check once or wait about six seconds. An incomplete scan cannot confirm absence |
| `暂停 250` | Delay in milliseconds, up to ten seconds per line and 30 seconds total |
| `点击 @120,80`, `双击 @180,140` | Click or double-click at an image point |
| `滚动 @200,180 -2`, `拖动 @50,70 到 @160,110` | Scroll by 1–10 notches, positive up, or drag within one control |

Enable **附带画面** for an image, **文字识别** for Windows OCR with an installed language and **画面操作** for image actions. Click the preview to insert a coordinate, measured from the image's top-left corner. Each gesture is marked for review. Geometry and pixels are checked again before dispatch. If the view changed, read it again and choose a fresh location. Some applications ignore these messages. If capture fails, try controls alone.

**Ctrl + N** opens a new task. Up to six tasks can run on separate targets. One instance queues tasks against the same window. The parallel tasks menu can copy a draft, switch panels or stop a single task. The new panel needs its own target and approval. The compact view keeps the task editor. Expand for the full inspection panel.

**Ctrl + S** saves up to 40 tasks. Loading one replaces the current draft and resets rehearsal. Tasks contain content and mode, with no screenshots or window grants. **Ctrl + K** searches windows, tasks and features. Use arrows and Enter to choose.

### Models, data and overrides

For **模型任务**, supply a complete HTTPS endpoint, model name and optional key. HTTP is allowed on loopback. Do not put credentials, query parameters or fragments in the URL. Choose Chat Completions or Responses and a maximum of 1–32 planning rounds, default 12. After approval, the service can receive the task, action summaries, control names and permitted images or OCR. Review each proposed action and check the final result. For Codex, open **接入 Codex → 检查接入状态**, review both paths and choose **连接此副本**. Restart Codex or start a new CLI session. MCP clients use their own models. See the [client guide](mcp.md#client-guide).

Settings and tasks are protected for the current Windows user under `%LOCALAPPDATA%\RCEasyControl`, including backups. Retaining the key is a separate choice. When model settings are not saved, the app can read `RCEASYCONTROL_URL`, `RCEASYCONTROL_MODEL`, `RCEASYCONTROL_KEY` and `RCEASYCONTROL_RESPONSES` from its process environment. Keep keys out of public scripts. Voice files live under `Voice\zh-en-1` in the same data directory. Portable builds also use it. Uninstall keeps user data.

Set `RCEASYCONTROL_CAPTURE=standard` in the launching process to use the standard graphics path. For applications that rarely emit control notifications, `RCEASYCONTROL_WAIT=poll` selects timer-only checks. Relaunch from a fresh environment to return to automatic selection.
