# 使用指南 · User guide

[第一次使用](#先试一个任务) · [语音](#语音和快捷操作) · [桌面讲解](#桌面讲解) · [排障](#出现问题时) · [English](#english) · [MCP](mcp.md)

## 先试一个任务

在 Windows 10 2004 或更高版本、Windows 11 的 x64 系统上打开 RCEasyControl，需要 .NET Framework 4.8。第一次可以从**试跑离线示例**开始。程序会打开一个独立的「行程查询」练习窗，填入上海，点击查询，再确认出现「已查询 上海」。练习用虚构行程数据，在本机完成。用本地指令时也可以直接写好步骤再运行，无需配置模型。需要单独打开一扇空白练习窗时，可在程序目录用 PowerShell 运行 `.\RCEasyControl.exe --practice`。

1. 保持练习窗打开且未最小化。回到主面板，选中「行程查询」，保持**后台**和**本地指令**，按 **Ctrl + R** 读取窗口。
2. 替换任务框里的示例文字，保留**仅演练**，按 **Ctrl + Enter**。在「记录」查看程序找到了哪些控件。

```text
在「目的地」输入 苏州
点击 查询
等待出现 已查询 苏州
```

3. 取消**仅演练**，点**后台执行**。核对窗口、填写内容和查询动作，点击**允许本次操作**。任务应读回「已查询 苏州」并报告「已核对结果」。保持练习窗在显示器范围内，可以用主面板挡住它再试一次，换个城市让新旧结果容易区分。

本地演练按当前页面检查指令和目标控件，跳过写入、点击和等待。需要先打开下一页才能找到的控件，可以分成两段练习。实际运行会重新读窗口，在投递前复核。查询按钮收到点击与查询成功是两件事，请用任务最后一行看到的文字核对结果。

## 选窗和后台操作

在**目标窗口**列表选择窗口，或按住准星拖到要操作的窗口再松开。新打开的窗口可点**刷新**。按 **Ctrl + R** 读取，按 **Ctrl + F** 筛选控件名称或 `#编号`。双击控件行、在行上按 Enter，或点**插入指令**，都可把对应动作带入草稿。输入框指令可能带有待填写文字，运行前先编辑。更换页面后重新读取再使用编号。

| 方式 | 怎么用 |
| --- | --- |
| **后台** | 默认方式。向支持的编辑框、按钮和复选框等控件定向投递，系统鼠标可留在别处。遇到只支持 Windows 辅助功能的控件会停止。应用仍可能自己弹窗或切到前台。 |
| **自动** | 优先用后台路径。控件需要辅助功能时，该步会要求你明确允许前台协作。适合先用后台试跑、再处理少数需要焦点的控件。 |
| **前台** | 每个操作先核对，随后由你手动切到目标应用。允许后有 15 秒切换，松开键鼠后静候约 1.2 秒，随后获得最多 8 秒的前台操作时间。再次动键鼠、失焦或到时即中止这次授权。 |
| **引导** | 保持**本地指令**，在练习窗试问「查询按钮在哪」。点**指给我看**，在主面板看标记或提示，再自行操作。若提示在 12 秒内切回目标窗口，可切回看短时标记。目标或位置对不上时，请重新读取。 |

切换路线后会回到演练状态。使用自动或前台时，等界面提示再切换。程序发现后台操作后目标切到了前台时，会暂停未执行的步骤。出现新对话框时先检查它的内容，需要继续处理时重新选窗和核对。

**批量确认**适用于同一次后台本地任务中 2–12 个不同、可提前核对的低风险控件。整张确认单只覆盖列出的动作，程序逐个核对目标。富文本、单选、坐标、选区按键及需要前台的动作都应单独核对。含「等待画面变化」的脚本也会逐项确认。可在**设置 → 可核对的后台指令一次确认**中关闭合并核对。操作确认在 45 秒后自动取消。

**修改填写内容**时，先在本地确认页检查实际填写值和数字位数。展开「逐字核对」可以看前导零、大小写和空格。点「修改此值」会取消本次确认，返回并选中对应文字。浮窗口语可先整理成指令再修改。修改后需要重新运行和确认。若前序步骤已经完成，重新读窗后只提交仍需执行的步骤。

**停止与撤回**。点任务中的**停止任务**，或在运行期间短按两次 Esc，间隔不超过一秒。也可以在**并行任务**里单独停止一个正在运行的任务，或从托盘点**停止全部**。停止结束后续执行，已送达的动作仍可能生效。遇到「结果未核实」「已发出」或中途停下时，先读取目标、看**记录**和应用实际结果，再决定是否重试。若目标应用支持撤销，可在原应用核对后使用它的撤销。草稿的撤回上一句、预览的撤回上一笔各自只影响草稿或标记。

**兼容性**。保持目标还原或最大化。标准控件通常容易识别，浏览器、WPF 或自绘应用取决于它们提供的控件和操作能力。高权限应用、锁屏或安全桌面、受保护页面、独占游戏和某些自绘窗口可能无法读取或操作。程序以当前账户运行。检测到密码控件时会暂停。某些网页或自绘界面尚未向 Windows 报告密码控件，程序便无法据此阻止操作。请避开登录、支付和含机密的页面。截图还要求窗口位于显示器范围内。

## 语音和快捷操作

### 在主面板按住 F8

先读取练习窗，用空白草稿试说「在目的地输入上海，然后点击查询」。按住 **F8** 说完再松开，此时会把听写结果填入草稿。等待或核对条件也可以直接键入。先检查转写中的名称、数字、否定词、多步顺序，再按 **Ctrl + Enter** 演练。如果听写显示「填入草稿」，请先核对原话、控件、动作和要填写的值。按下后程序会重新读取目标，身份、名称或授权发生变化时请重新听写。「听写时在选定窗口预查控件」可在本机提前找候选。听写有歧义时，请手动写清控件名称或编号。改写后用 **Ctrl + Z** 撤销，若有歧义的原句又回到输入框，仍需核实。按 **Esc** 可取消本次听写，切离主面板会结束按住 F8 的录音。按住听写最长两分钟。

打开 **听写时在选定窗口预查控件**，按 **Ctrl + R** 手动读窗后的 30 秒内，试说「查询按钮在哪」或「在目的地输入上海」。程序等转写稳定至少 220 毫秒，再用刚读到的控件核对名称、类型和位置。如果能唯一识别，会在可见的控件行画虚线。已有 8 秒内的整窗预览时，也能在图上指出位置，不为描边另外截图。改口、松键、过期或换窗都会清除提示。F9 连听等每个分句结束后再定位。提示只供查看，不会点击。

- 点**听写**适合短句，可再点一次结束。增强模式会在约 2.8 秒的停顿处尝试断句。长句或要改口时，用按住 F8 的方式。
- 草稿里有口语时，用**整理口语**或 **Ctrl + J** 转成指令。可先选中一小段，保留其他内容。再次按下可还原刚整理的原话。在本地指令模式下，说「找窗口 记事本」或「找任务 每日查询」可打开结果供你选择。
- 可选的**按住 F8 说完后直接核对后台操作**要求主面板空白草稿、后台本地指令，并已用 **Ctrl + R** 读取当前窗口。两分钟内，单步或多步指令都需要用准确、唯一的控件名称。仅预查、只说编号、同音或改口时请先手动检查。松开 F8 后可以直接演练或打开核对页。演练时控件列表未变，仍可在原来两分钟内继续说。实际执行仍需确认。
- 可选的 **Ctrl + Alt + 空格** 用于在其他应用中按住说话。授权绑定设置该快捷键的任务窗，草稿回到那里。提示条只显示录音状态和电平。输入设备同一时间只供一个任务收音，其他任务仍可运行。

### 在协作浮窗连听

选中练习窗，按 **F9** 或点**协作**打开浮窗。浮窗保持焦点时，点击**连续说话**或按一次 **F8** 开始本机听写。每次最多 45 秒。可以分句说，查看累计片段。可单独说「撤回上一句」「重听上一句」或「结束语音协作」，也可点**结束说话**。重听由本机声音朗读。离开浮窗会取消本次听写。

点**加入输入框**后编辑文字，或点**丢弃这段**重来。试在浮窗输入「查询按钮在哪」，点**指给我看**。只想检查步骤时，在主面板选好目标、**本地指令**和**仅演练**，结束听写，在浮窗写明控件名称或编号，点**演练这份草稿**。草稿会保留。浮窗里的**帮我做**和 **Ctrl + Enter** 会进入实际操作核对，即使主面板勾着**仅演练**。确认前请核对窗口、文字和动作。任务中点**改方向**或开始**改口说话**，会打断旧任务。核对窗口当前状态，再提交新要求。再次按 **F9** 或点**收起**可关闭浮窗视图，结束正在进行的连听和实时连接。

**先问位置，再请它点。** 在本地指令模式的浮窗，用「查询按钮在哪」和**指给我看**找出按钮。两分钟内说或写「帮我点它」，再点**帮我做**，检查弹出的单次确认。仅支持名称为「查询、搜索、查找、查看、预览」或对应英文的低风险按钮。程序重新核实控件和位置，如果换过目标、改了路线、收起过浮窗或出现新的同名项，请重新指明目标。只看到听写时的虚线，还需要先用**指给我看**确定位置。

**先找复选框，再明确开或关。** 在行程查询练习窗试问「只看直达在哪」。点**指给我看**后说「帮我打开它」，再点**帮我做**。已勾选会报告无需操作。需要改变时，核对页写清当前状态和目标状态。确认后只尝试切换一次，读回预期勾选状态才报告成功。也可以说「把它关掉」。此操作限状态明确、名称唯一的复选框，名称须为「只看直达」「深色模式」「夜间模式」或对应英文。支持可定向操作的传统 WinForms 复选框。部分 WPF 窗口还可选**自动**或**前台**，允许后按提示切回目标。若位置列表里有同名文字，请选复选框。Windows 辅助功能无法预先区分所有三态控件，半选时程序会停止，请手动核对。目标正在变化时请先停下。程序会在检查前台许可后再次读取 WPF 勾选状态。Windows 把读状态和切换分成两次调用，如果应用恰在其间自行改变状态，开关仍可能被反向切换。遇到「结果未核实」请先重新读窗。读到勾选不代表应用已经保存设置。

### 安装增强语音

默认听写使用 Windows 桌面语音识别器。在**设置 → 本机听写语言**选择可用语言。中文专名、同音词经常听错，或需要中英文混说时，建议尝试增强语音。在**设置 → 在线安装**从上游下载两个原包，合计约 142 MB。也可点**离线导入**，按住 Ctrl 同时选中两个原始 `.tar.bz2` 文件，保留压缩格式。导入也接受按要求打包且校验通过的语音 ZIP。选中**中英混合 · 本机增强**，点**保存设置**。

| 官方原包 | SHA-256 |
| --- | --- |
| [Windows x64 · sherpa-onnx v2.0.4](https://github.com/k2-fsa/sherpa-onnx/releases/download/v2.0.4/sherpa-onnx-v2.0.4-win-x64-shared-MT-Release-no-tts-lib.tar.bz2) | `cb82aa455d4058ab68b64ba0db79f35aabc407c93b679608116555ea1b6a18ae` |
| [X-ASR 中英混合模型 · int8](https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-x-asr-160ms-streaming-zipformer-transducer-zh-en-punct-int8-2026-06-05.tar.bz2) | `8a6fca056e1a342546edd78be4d50274e2c01898e7b8ae8fc336f6410319c399` |

导入原包需要 Windows 自带的 `tar.exe`，建议预留 1 GB 临时空间。安装时核对原包和实际使用的组件。出现版本或占用提示时，先关掉正在使用语音包的其他实例，再检查原包。

如果设置页显示文件损坏，点击**备份并在线重装**或**备份并离线替换**，确认目录后再继续。只对可安全检查的普通本地 NTFS 目录提供自动替换。新包完成校验后，原目录才会改名为 `zh-en-1.backup-…`。拒绝确认、取消选档或在准备新包时取消，都会保留原目录。替换途中出错会尝试自动恢复，遇到目录被占用或无法自动恢复时，请先保留提示的备份和暂存目录。

手动恢复时，退出所有使用该包的程序，在 `%LOCALAPPDATA%\RCEasyControl\Voice` 下把现有的 `zh-en-1` 另行改名留存，再把选定的备份改回 `zh-en-1`。重新打开设置核验文件。原包本身已经损坏时，恢复原包只会回到之前的状态，仍须重新安装完整的官方包。

安装后可断网听写。增强引擎默认在内存保留 60 秒，可选按需释放、15 秒或 300 秒。「按需释放」在开始听写时加载。预热只准备模型，主动听写才会打开麦克风。本机听写不会保存录音文件。可选组件的许可和使用条款见 [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx/blob/v2.0.4/LICENSE)、[ONNX Runtime](https://github.com/microsoft/onnxruntime/blob/v1.28.2/LICENSE)、[第三方声明](https://github.com/microsoft/onnxruntime/blob/v1.28.2/ThirdPartyNotices.txt) 和 [X-ASR 模型卡](https://huggingface.co/GilgameshWind/X-ASR-zh-en)。

## 本地指令

一行一条，最多 32 条有效指令、总长 8,000 字符。名称须能唯一定位。`#编号`来自你刚读到的控件列表。表里的编号和坐标是语法示例，使用时请换成实际值。

| 示例 | 作用 |
| --- | --- |
| `输入 上海`、`在「目的地」输入 上海`、`在 #4 输入 上海` | 替换整个字段，最多 2,000 字符。省略名称或编号时须只有一个匹配输入框。富文本的原格式可能丢失。 |
| `点击 查询`、`切换 只看直达` | 按下按钮或反转复选框状态。 |
| `选择 「项目名称」`、`选择 #7` | 选择单选项或支持选择的树节点、列表项、详情数据项。遇到同名项目请使用当前编号。 |
| `展开 #3`、`收起 「目录」` | 展开或收起提供辅助功能的组合框和树节点。控件行显示当前状态，插入时可选择动作。自动或前台模式逐步确认，再按提示切到目标窗口。 |
| `调节 #5 60`、`滚动到 #6 75%` | 用辅助功能调节数值或设置纵向滚动百分比。 |
| `按键 #4 Ctrl+A`、`按键 #4 Shift+End` | 单独核对后调整支持后台操作的编辑框选区或插入点。支持 `Ctrl+A` 和带可选 `Ctrl`、`Shift` 的 `Home`、`End`。 |
| `核对 已查询`、`等待出现 已查询 苏州`、`等待消失 加载中` | 查找控件名称或已开启 OCR 得到的文字片段。核对立即检查，等待约 6 秒。控件读取不完整时无法确认消失。 |
| `暂停 250`、`等待画面变化 4000` | 单位为毫秒。暂停每条最多 10 秒、合计 30 秒。等待画面变化默认 4 秒，允许 1–15,000 毫秒，需要**附带画面**。 |
| `点击 @120,80`、`双击 @180,140`、`滚动 @200,180 -2`、`拖动 @50,70 到 @160,110` | 以预览图左上角为原点。滚动每次 1–10 格，正值向上。拖动起终点须在同一控件内。 |

展开和收起通过主程序的本地指令和模型任务提交。可用「整理口语」把「展开编号三，然后收起目录」写入草稿，核对编号和名称后执行。

树节点和详情数据项通过辅助功能选择。在**自动**或**前台**模式，按确认提示手动切到目标窗口。选择会使该项成为组内唯一选中项，原有多选会清除。已选状态显示为「[已选]」，按名称选择时填写项目原名。 部分应用会在展开节点时自动改变选中项。检测到这一变化后将停止后续步骤，请重新读取并核对。

**画面、文字和局部**。勾选**附带画面**，按 Ctrl + R。需要找画面上的文字时，再勾选**文字识别**并读取，在右侧**识别文字**页筛选或复制。OCR 使用 Windows 本机语言包。识别结果可能有遗漏或错字，发送或执行前核对图中文字。

- 打开右侧**工具**或右击预览，选**等待窗口变化 10 秒**。只想观察一块区域时选**框选等待变化区域**，再拖出范围。画面变化会刷新并标示位置。要验证业务结果，再核对文字或状态。
- 在完整预览上 **Shift + 拖动**可读取高清局部。识别小字时，先启用**文字识别**，再在完整预览中框住要读的行。程序会用对应的原始像素识别文字。选区内容变化时会提示重新框选。用 **Ctrl + R** 返回完整窗口。要在预览上标注，可在工具菜单选指针、箭头、矩形框、画笔或便签。鼠标移到某一笔左上角点 ×，或用**工具 → 删除指定标注**按序号和位置删除单笔。删除后可把保留的笔迹重新投影到目标上。
- 需要照着画面点选时，开启**画面操作**并重新读取。单击预览会插入坐标指令。逐次确认前先看标记是否落在预期的目标上。位置、控件或像素变动后重新读、重新选。部分程序不会响应定向画面操作。 想看更清楚的落点、滚动和拖动方向时，在预览**工具**或确认侧栏勾选**显示动作指引**。这枚指针只在面板里显示，标有「预览」或「待确认」。开关仅对当前任务窗生效。
- 想连着看同一个窗口，点**持续观察**。它只在本机读取，发现画面或控件变化时更新结果，最长十分钟。主面板最小化会结束观察。

## 多任务和设置

**Ctrl + N** 新建任务窗，**并行任务**也可打开任务列表或复制草稿。最多 6 个任务窗。同一实例中，不同目标的窗口可以并行。脚本、模型任务、实时建议与跟随操作共享同一目标的队列，等待核对和读回期间也会占用队列。轮到时会复查窗口，跟随操作还会检查时效。独立运行的 MCP 服务和其他进程不共享这条队列，请避免把同一窗口同时交给多个程序。每个任务独立选窗和确认。等待某个任务确认时，可以切到另一个任务窗口。常用任务用 **Ctrl + S** 保存，任务库最多 40 项，保存任务文字及本地或模型模式。载入会替换草稿并切回演练，请重新核对窗口、执行路线和编号。

托盘图标可**打开面板**或**收起面板**，也有**麦克风静音**、**停止全部**、**设置**和**退出**。从托盘收起主面板会停止该面板中运行的任务与观察，并结束当前听写或实时协作。重新打开后，请核对已送达的动作和窗口状态，再提交剩余步骤。需要彻底结束时用**退出**。

引导时也可以输入「黑底黄字」「白底黑字」「蓝底白字」或「黑底白字」更改这次的标注配色。在**设置**可调整 OCR 语言、动作速度、桌面标注配色、本机朗读声音和任务阶段提醒，也可设一个全局面板快捷键，例如 `Ctrl+Alt+R`。勾选**用此快捷键在当前应用旁打开协作浮窗**后，按该键会预选当前应用，麦克风和画面由你另行开启。再次按键可停止当前任务并收起浮窗。若组合键被占用，改用另一组。想听草稿或记录中的一段文字，可先选中文字，在**工具 → 朗读选中文字**核对后播放。任务库和保存的设置位于 `%LOCALAPPDATA%\RCEasyControl`，由当前 Windows 账户的数据保护机制加密。增强语音组件位于同目录的 `Voice\zh-en-1`。

| 快捷键 | 在哪里、做什么 |
| --- | --- |
| **Ctrl + K / L** | 主面板中快速查找窗口、任务和功能，或直接打开窗口列表。 |
| **Ctrl + R / F** | 读取目标，或筛选当前控件和已识别文字。 |
| **Ctrl + Enter / S / N / J** | 运行当前任务或演练、保存任务、新建窗、整理口语或还原原话。 |
| **F8 / F9** | 主面板中按住 F8 听写，按 F9 打开或收起协作。协作浮窗里点按 F8 开始或结束连听。 |
| **Esc** | 取消当前听写或关闭正在打开的核对面板。运行期间连按两次停止后续动作。桌面讲解中单按一次结束。 |

## 配置模型任务

只在想用自然语言交给模型规划时，打开**设置 → 任务模型**。填写服务商提供的完整接口地址和模型名，按需填写密钥。使用 HTTPS，本机回环地址可用 HTTP。接口地址中请去掉账号、查询参数、片段和密钥。默认 **Chat Completions**，服务使用另一格式时勾选**使用 Responses 格式**。规划默认 12 轮，可设 1–32 轮。快速模型可选，用同一接口下你指定的型号，计费依服务商而定。

1. 先选一扇只含练习数据的窗口。用**模型任务**描述希望到达的结果，例如「在目的地填入杭州，点查询，看到已查询杭州后结束」。先用**仅演练 → 规划下一步**。
2. 核对目标窗口、服务、模型及发送范围。演练也会在授权后请求模型，可能计费。正文、控件名称、已执行动作摘要、已启用的窗口画面和 OCR，以及你填写的自定义偏好，可能随请求传给所选服务。
3. 实跑时逐项核对模型建议，允许后才会操作。模型报告完成后请亲自核对结果。可以在核对处拒绝，或用停止按钮中断后续请求和动作。已发出的数据可能由服务保留。

可勾选**保留此接口和模型设置**保存接口和模型。要一并保留密钥，另勾选**使用当前 Windows 账户加密保存密钥**。未保存模型配置时可从启动进程读取 `RCEASYCONTROL_URL`、`RCEASYCONTROL_MODEL`、`RCEASYCONTROL_KEY` 和 `RCEASYCONTROL_RESPONSES`。接入 Codex 或其他 MCP 客户端由客户端配置模型，可从标题栏点**接入 Codex**检查接入状态。每次共享只选一个窗口，客户端可在勾选的权限范围内发起读取，控件、画面或识别文字随后交给客户端。操作另行确认。点**停止共享**撤回授权，闲置五分钟也会关闭共享。详见 [MCP 接入指南](mcp.md)。

用协作浮窗运行普通模型任务后，若同一窗口出现**继续上次**，可点开查看要沿用的过往要求，再输入本次新增或修改的内容。最多沿用最近三条符合条件的手输要求，三分钟后失效。程序不会带上上轮模型的回答。想引用回答里的具体步骤，请在本次要求中写明。每次续接仍要核对随请求发送的文字，提议的动作另行确认。

## 实时协作

在浮窗打字或本机连听，可以一直使用本地指令。要连接实时模型，先选普通窗口，打开浮窗并点**实时连接**。这与「任务模型」的 HTTPS 配置是两处入口。服务须兼容 Realtime WebSocket，地址路径以 `/realtime` 结尾。远端使用 WSS 和本次连接专用密钥。无密钥的本机回环服务可使用 WS。密钥在核对窗单独输入，只用于本次连接。

1. 核对服务、窗口、费用和选项，勾选确认，再点**仅本次连接**。文字轮次会重新读取当前控件，发送本轮文字和最多 48 个可用控件的名称、能力。默认从文字开始。要附上 JPEG，先在主面板开启**附带画面**，在连接核对时再授权。
2. 先点**发送指令**，例如「查询按钮在哪里？」。收到带控件的建议后，点实时浮窗里的**指给我看**。应用会在本机重新读取该控件并在主面板的控件列表中选中。请在 12 秒内切回目标窗口查看桌面指引。纯文字连接也能使用。建议过期或控件变化时，请重新提交指令。
3. 在主面板选**引导**后再连接，整次连接仅用于引导，由你自行操作。选择执行路线时，可另点**核对建议**，在主面板确认目标和操作。实时浮窗里的**指给我看**用于定位已收到的建议。本地浮窗里的同名按钮用于提交输入框中的定位请求。
4. 想接着当前文字要求提问，请写好新内容并点**补充说明**。悬停可查看要沿用的文字开头。已授权画面时，点**补充画面**会重新读窗并发起新请求，保留输入框里尚未发出的草稿。也可在连接前单独允许画面跟随。同一轮最多补一张变化图，每次检查至少间隔 0.8 秒，整次连接最多检查 24 次，补发最多 8 张且合计最多 256 KiB。
5. 需要直接上传音频时，连接前单独允许语音直传，连上后再点**语音直传**开始。语音带图还有独立选项。语音另起一轮，之后要继续补文字或补图，请先用**发送指令**开始新的文字轮次。一次连接最多两分钟，每轮音频最多 15 秒、累计最多 90 秒。浮窗失焦、静音或点**停止收音**会结束采集。收起浮窗、切换授权目标或最小化主面板会断开。
6. **暂停本轮**取消当前回复、停止收音和跟随，保留连接及输入草稿。恢复后需手动提交，收音和跟随分别恢复。点**断开连接**可结束本次授权。

浮窗显示剩余时间、请求轮数和累计 token。用量阈值默认 32,000，可填 512–1,000,000。用量按服务报告或保守估算。过半会暂停收音和新请求，核对后可继续。达到阈值后不会启动新一轮，最后一轮仍可能超过阈值。图片、音频和文字均可能产生费用，额度与留存按服务商规则处理。

## 桌面讲解

想问「这张图是什么意思」时，点目标栏的**桌面讲解**。Windows 会让你挑选一扇窗口或一台显示器，优先选练习窗，范围更清楚。讲解是只读的，标记只画在讲解预览上。需要核对或执行选定窗口的操作时，用协作浮窗。

1. 选好后先在本机预览。拖动框选要看的区域，点**全幅**取消框选。点**识别文字**可对当前画面或选区做一次本机 OCR。可在问题框打字，也可点**本机听写**或按 F8 开始，再按一次结束并检查文字。
2. 要请模型讲解时，填好问题，点**核对讲解范围**。检查左侧定格的实际画面、问题、WSS 服务、模型和临时密钥。内容确认后选**只发这一张**。远端收到这张图和问题，听写仅用于生成问题文字。若 Windows 无法保护讲解窗口，本次只能在本机预览。
3. 需要追踪同一范围时，在授权前勾选**画面变化时继续讲解**，确认**允许跟随并提问**。通知和切换后的内容也可能出现在新图里。每次补图至少间隔 1.5 秒，合计最多 20 张、3 MiB，发送图长边最多 960 像素。用量阈值为 32,000 token，过半暂停跟随，核对后可继续。服务可能计费并保留资料。
4. 用**断开讲解，继续本机预览**撤回后续发送授权，或按 **Esc**、点**结束**关闭。预览最长两分钟，来源关闭、不可用或尺寸变化，以及最小化或关闭预览时会结束。已发出的图和问题无法收回。

## 出现问题时

| 现象 | 检查 |
| --- | --- |
| 窗口找不到或控件少 | 恢复窗口，刷新后重选。先去掉密码页面或弹窗。仅控件的读法也可能找不到自绘区域，可先试引导或读取画面。 |
| 画面黑屏、读取失败或坐标变了 | 把目标移回显示器并重新读取完整窗口。受保护的内容可能不可采集。可关掉画面和 OCR，仅用控件。 |
| 确认后没看到效果 | 看**记录**，重新读取目标。核对新旧结果、窗口是否弹出了确认页、是否操作了正确控件。回执不明时先查实际结果。 |
| 没有声音、听写太早结束或有错字 | 检查托盘静音、Windows 默认输入设备、桌面应用麦克风权限和所选识别语言。用短句比对文字，含长停顿时按住主面板 F8。增强引擎初次加载可能更慢。 |
| 实时连接失败或建议失效 | 检查地址协议和路径、模型是否支持所用输入、密钥、网络、额度与剩余时间。建议过期时用当前窗口状态重新提交。 |
| 需要核对耗时 | 打开右下角**耗时**，查看读取、等待确认和动作阶段。先用同一练习窗复现并记录操作提示。 |

排查采集时，可在用于启动程序的 PowerShell 中设 `$env:RCEASYCONTROL_CAPTURE = 'standard'`，再从同一终端启动。应用很少发送控件通知时，可用 `$env:RCEASYCONTROL_WAIT = 'poll'` 试定时复查。从新终端按默认环境启动即可恢复通常的选择。参阅 [性能与测试说明](performance.md)。

### 轻量自检

- **后台与确认**。用练习窗执行开头的苏州任务。先演练，再在核对单上拒绝一次，查看练习窗结果是否保持原样。随后允许，检查「已查询 苏州」。若设置了批量确认，这两步应出现在同一张单上。
- **停止后读回**。以已完成的练习窗为起点，先手动把目的地改成另一个城市，暂时别点查询。再运行下面两行。在五秒暂停内点**停止任务**。重读后，对照暂停前练习窗的查询结果。

```text
暂停 5000
点击 查询
```

- **画面和引导**。有完整预览时，按住 Shift 拖出局部，再按 Ctrl + R 返回。试用**等待窗口变化 10 秒**，在练习窗手动换一个城市并查询，检查画面有无更新。最后用引导问「查询按钮在哪」，核对标记或提示指向的控件。
- **语音和预览**。在主面板按住 F8，或用 F9 打开浮窗后点**连续说话**，试一句短话并核对草稿。若没有可用识别器，可以手工输入同一句并用 Ctrl + J。打开**桌面讲解**，选练习窗并框选，不连接服务也可以完成本机预览自检。

## English

### Try the practice window

Click **试跑离线示例** for an offline fill, click and result check. Select the **行程查询** practice window, keep it restored, and press **Ctrl + R** to read it. In **本地指令** mode with **后台** selected, replace the draft with these lines. The practice form uses Chinese labels.

```text
set 「目的地」 Suzhou
click 查询
wait for 已查询 Suzhou
```

Press **Ctrl + Enter** with **仅演练** checked to inspect the current page. Uncheck it and run again. Review the targeted window and actions, then choose **允许本次操作**. Look for **已查询 Suzhou**. After stopping, read the window again before retrying, since earlier actions can already have taken effect.

### Find and read a window

Press **Ctrl + L** or drag the crosshair to a window. **Ctrl + R** reads it. **Ctrl + F** filters results. **后台** sends supported background actions, **自动** asks before falling back to foreground, **前台** requires a manual switch and ends the current authorization if you take over with the keyboard or mouse, and **引导** shows where to act. **附带画面** enables captures and **文字识别** uses installed Windows OCR. Shift-drag a region for detail and press Ctrl + R to restore the full view. **工具** offers a ten-second wait for window or region changes.

### Dictate and review

Hold **F8** in the task panel, then release and review the draft. Press **F9** to open **协作**, then click **连续说话** or tap **F8** in the companion for up to 45 seconds of local dictation. Finish and choose **加入输入框** to edit the result. Try **指给我看** for guidance. In the companion, **演练这份草稿** rehearses a local draft while **仅演练** is checked on the main panel. **帮我做** and Ctrl + Enter in the companion request real actions for review even when the main panel is set to rehearse. Use **设置** to select a Windows desktop recognizer or [install enhanced local dictation](#安装增强语音). Ctrl + J arranges spoken text into local instructions.

With the local voice preview enabled, a recent manual read lets the panel outline an unambiguous control while you speak. A partial transcript never clicks. In local mode, use **指给我看** on a query or search button, then say “click it” in the same companion within two minutes and select **帮我做**. Recheck the named control and allow the action once. A changed position, window or ambiguous target requires a new guide. For the **只看直达** checkbox in the practice window, ask **只看直达在哪** then **打开它** or **关闭它**. A matching state needs no click. A different state requires approval for a single toggle and a matching readback. Eligible WinForms checkboxes support background control. For eligible WPF checkboxes use **自动** or **前台**, select the checkbox if its caption also appears, and follow the foreground prompt. Verify any indeterminate state yourself. Keep the target stable during the action. Check persistence in the target app separately.

### Commands and tasks

Use one instruction per line, up to 32 lines and 8,000 characters. Refresh control IDs after the page changes. Use `verify text` to check, `wait for text` or `wait gone text` to wait about six seconds, and `wait change 4000` with captures enabled to wait for a visual change. A background review can cover 2–12 eligible, distinct controls. Reviews time out in 45 seconds. Press Esc twice within one second to stop active tasks, or use the task or tray controls. **Ctrl + N** opens another task window, up to six. Jobs for the same target are queued within the instance. **Ctrl + S** saves a draft to the task library.

### Models, data and overrides

**模型任务** asks for an HTTPS model endpoint, model name and optional key. HTTP is available on loopback. Authorize the data before the request, including when rehearsing. **实时连接** in the companion uses a Realtime WebSocket endpoint. It grants one window for up to two minutes. Images, direct audio and image following have separate opt-ins. Use **补充说明** to add text to the current written request or **补充画面** to refresh its image without submitting your draft. Sending audio starts a new turn. Submit a new written request before adding details again. For regular model tasks, **继续上次** includes up to three recent eligible typed requests and omits earlier responses. Review proposals locally. **桌面讲解** uses the Windows picker to preview a window or display. Use the local OCR or choose a region and review a question with one picture before sending. Its reply provides guidance in the preview. Both online features may incur provider charges. Check the scope, usage and retention terms before connecting. Offline practice, local instructions and local dictation require no model service. For client-managed models, see the [MCP client guide](mcp.md#client-guide).
