# RCEasyControl 1.7.13 使用指南

[开始使用](#开始使用) · [切换模型](#切换模型) · [系统代理](#系统代理) · [执行与停止](#执行与停止) · [语音与浮窗](#语音与浮窗) · [本机查看和共享](#本机查看和共享) · [详细日志](#详细日志) · [常见问题](#常见问题) · [更新](#更新) · [English](#english)

## 开始使用

使用装有 .NET Framework 4.8 的 Windows 10 2004 或更新版本，或 Windows 11，均为 x64。安装版从开始菜单打开，便携版完整解压后双击 `RCEasyControl.exe`。 [v1.7.13 下载](https://github.com/RulerCor/RCEasyControl/releases/tag/v1.7.13)

1. 首次打开 **连接模型** 时，可以点 **试试离线示例**。程序只在自己打开的「行程查询」练习窗里填入上海、点查询并读回结果。之后可从 **设置 → 离线练习** 再试。
2. 日常任务需要先连接模型。在 **连接模型** 里选服务和模型，服务需要 API 密钥时请填在专用框，再点 **加密保存并继续** 或 **完成设置**。稍后可从输入框下方的 **模型名** 或 **设置 → 模型与速度** 回到这里。
3. 打开你想操作的应用。在主界面输入一句话，按 **Enter** 或点发送箭头。**Shift + Enter** 可以换行。也可在空输入框按住 **F8** 说一句，松开后转写并提交。

直接说「在记事本里输入上海」，或说「在当前窗口的搜索框输入杭州，再点搜索」。只想找位置，可以问「查询按钮在哪里？指给我看」。只问问题时，程序可直接回答。要查看窗口时，则优先按你说出的应用或文档名查找，未点名时跟随当前应用。有多个同名窗口时可以说或输入名称、序号，如「第二个」。明确点名受支持的应用时，可以尝试还原其唯一的最小化窗口。也可以说「打开微信」或「点任务栏上的微信」。只有目标明确并且系统提供可用入口时才会执行。被遮挡的后台窗口和最小化窗口是两种不同状态。

直接输入或说出任务。可以在任务里指定应用或文档，例如「打开 Chrome，搜索今天的天气」。没有指定时，使用当前应用。点输入框旁的 **＋** 打开工具栏，查找语音设置、听写草稿及更多工具。需要选择窗口或补充信息时，可以在屏幕顶部常驻条里说出答案、输入文字或点击选项。

点标题栏的齿轮进入设置。可切换 **深色外观**，也可在 **界面语言** 下选择简体中文或 English。详细日志预览、复制和导出统一使用英文。

## 切换模型

点输入框下方的 **模型名**，再点一条已保存的连接即可切换。对勾标出当前模型。切换会保留输入框草稿，清除上一次跟进的上下文。仅切换模型不会发送任务，也不会自动获取模型列表。

- **增加连接**。点 **添加或编辑模型**，可以换服务、选另一个模型或者改速度档。同一服务地址、接口格式、模型和速度档只保留一条，重新保存会更新这条。最多保留 48 条。新选中的已保存模型会在下次启动时优先使用。
- **密钥**。点 **加密保存并继续** 后，密钥由当前 Windows 账户加密保存。改变服务、接口地址、工作空间或协议会清空编辑框中的旧密钥。只记住模型时，重开后需要时再补密钥。要临时试用另一个模型，展开 **更多选项**，选 **仅本次使用**。将同一条记录改为仅本次使用会移除它在磁盘上的保存项，其他模型仍保留。
- **移除**。点模型右侧的 **移除**，再点 **确认移除**。清除对应记录不会注销服务商那里的密钥。同一实例内仍在使用这条记录的并行任务会停止。其他已保存的连接可以继续使用，另行启动的程序实例可能仍在使用旧设置。
- 对支持的模型，速度列表会提供 Fast 或 Ultrafast 等档位。更快的档位可能加价，对账户和地区有要求。默认使用服务商自己的速度。受影响的旧连接任务会在切换模型时停止。持续对话中可以说「结束对话」，换好模型后再开启。
- 保存失败时，页面会指出设置文件被占用、权限不足等可能原因，并可展开查看诊断记录。切换已保存模型时，点 **仅本次使用** 可在当前会话切换，退出后仍使用磁盘上的原设置。在模型编辑页也可通过 **仅本次使用，保留原设置** 继续。

## 系统代理

打开 **设置 → 系统代理**，勾选需要跟随 Windows 代理的服务商，点 **保存设置**。例如只勾选 OpenAI，DeepSeek 和局域网服务继续直连。初次添加模型时也可以展开 **更多选项**，先选 **此服务商使用系统代理**，再点 **获取模型**。在模型表单中取消或切到别的服务后保存，不会提交上一个服务未保存的勾选。

![按服务商选择代理，示例仅勾选 OpenAI 和 Google Gemini](../assets/system-proxy.png)

- 新装和从旧版升级时，模型服务默认直连。已选服务使用 Windows 的设置，包括代理例外和自动配置脚本的直连决定。系统没有配置代理时，勾选后仍可能直连。应用不会替你安装代理，也不会改动 Windows 设置。
- 内置服务按服务商记录。自定义接口按协议、主机、端口和部署路径区分。同一部署下的 Chat Completions、Responses、模型列表和不同速度档共用选择。使用 `https://model.example/team/v1` 和 `https://model.example/office/v1` 可以分别设置。临时自定义地址不单独写入磁盘。
- 模型列表、文字和语音意图判断、多轮任务及图像请求遵循相同设置。实时协作和在线讲解的 WSS 使用相应 HTTPS 部署的选择。例如 `wss://api.openai.com/v1/realtime` 跟随 OpenAI。仅限本机的无密钥 WS 直接连接。
- 切换时，未完成的列表请求会取消。修改正在使用的服务商后，请重新提交受影响的任务。代理出错时应用不会另外尝试直连。程序不自动提交 Windows 登录凭据，不支持需要交互登录的代理或直接填写 SOCKS 地址。
- 本机转写不使用模型代理。更新和增强语音包有独立的下载连接，按照 Windows 网络设置工作。通过 MCP 接入的其他客户端自行决定怎样连接它们的模型。
- 可以按 **Ctrl + K** 查找「系统代理」。如果模型已连通，也可以说「打开系统代理设置」。

### 添加自定义地址

在 **模型与速度 → 添加或编辑模型** 选 **自定义兼容接口**，填入服务地址和模型 ID，或点 **获取模型**。支持 HTTP、HTTPS、局域网地址和自定义端口。填写 `http://model.example:8326/v1` 会按接口格式补全 `/chat/completions` 或 `/responses`。列举模型会请求同一部署的 `/v1/models`。完整的兼容接口地址也可直接使用。

HTTP 会明文传输密钥和请求内容，代理也可能看见这些内容。请在可信的网络中使用，远端服务优先选 HTTPS。把密钥放在专用框，地址中不要包含账号、查询串或片段。接口返回重定向时程序会停止，不会将凭据转发到新地址。

## 执行与停止

任务启动后，主面板可收至屏幕顶部，继续显示当前步骤、回执和停止入口。任务完成或中断后，面板回到原位。中断时可在恢复的主面板继续输入。常驻栏需要澄清时，会就地显示问题。可以说出答案、点击选项或打字。你可以在 **设置 → 回复与显示** 开启减少动态效果。

- **说完就做**。主界面的文字任务和普通持续对话会在选定模型和目标窗口内直接执行。程序优先查找窗口控件，按需读取窗口画面和识别文字。多个窗口匹配时，先澄清目标。换模型或切换应用会清理旧的跟进上下文。
- **在 Edge 或 Chrome 中使用页面入口**。例如说「在当前的哔哩哔哩页面搜索旅行视频」。助手会优先使用页面可见的搜索框、菜单和结果。需要搜索站点时，也可用浏览器搜索。只有用户给出准确网址、明确要求打开该网址，或当前页面确认了完整地址时，才直接打开链接。要找最早发布的内容，可以明确说「按发布时间找最早的一条」。遇到可见的图形人机验证时，助手可以按画面依次点选或拖动滑块、点击确认，再继续原任务。需要允许窗口画面和画面操作，并使用支持图像输入的模型。识别结果和成功率取决于模型与网站；达到本次任务上限会暂停。短信、邮箱验证码和账号二次认证仍需自行处理。
- **遇到变化先重看**。页面新开标签或控件布局变化时，会先重新查看。控件信息不足时，可根据选定窗口的画面定位可用入口。遇到阻碍时，连同初次尝试最多走三种路线。操作可能已经发出时，先核对结果再决定下一步。若没有可用办法，常驻栏会报告原因。
- **先看下一步**。想先看看模型会怎么做，可在 **+ → 更多** 里选择 **只看下一步**。需要自己操作时，选择 **指给我看**。指定查看范围和措辞有助于减少误操作。模型和语音识别都可能出错，涉及重要数据时请用指引或预览。
- 普通任务优先在前台执行。Windows 暂不允许切换焦点时，只在能可靠定位控件的情况下尝试兼容路径。说「后台」后会限定为后台操作。部分窗口必须位于前台才能接受输入，应用本身也可能弹出对话框或改变焦点。
- **看到边框时的键鼠控制**。屏幕边框表示正在向已授权的前台窗口发送操作。只有短暂的接管期间会拦截普通键鼠输入，动作结束、目标失焦或超时都会解除。需要手动接回控制时，快速按下并松开 **Esc** 两次。
- 青绿指针指向操作位置，描边标出将要填写的控件。动作已发出和读回结果会分别提示。窗口移动、遮挡、失焦或操作位置无法核实，相关标记会收起。未见到指针并不表示后台任务已停止。
- 想收起位置提示，可以说「清除指引」。**停止任务** 或行内的 **停止** 只影响这一项。也可以用 **全部停止** 或托盘的 **停止全部**，或快速连按两次 **Esc** 中断。已发出的动作仍可能生效。结果不明确时请先核对目标窗口，避免重复提交。

### 多个窗口同时做事

1. 打开两个名称不同的文档，例如周报草稿和素材清单。先说「在周报草稿里整理本周进展」，在第一项执行时接着说「另外，后台整理素材清单，标出片尾素材」，或在 **输入另一项任务** 中按 Enter 发送。也能一次说清两个不同窗口和各自的动作。
2. 在同一个主面板查看结果。点任务行可展开原要求和回执。**Ctrl + N** 直接回到任务输入区。一次最多处理六项，超过上限的组合会整组留待重试。
3. 不同窗口能同时等待模型或读取界面。同一个窗口依次处理。Windows 只有一个前台焦点，需要使用它的动作会轮流执行。后台操作取决于应用是否提供相应控件。
4. 只收起主面板时，仍可通过浮条和托盘管理任务。说「停」会停止本轮任务并保留对话。说「结束对话」可同时关闭这次会话与收音。程序关闭前请留意未提交的草稿。

任务需要选窗时，可以说候选窗口的完整标题。只有一项并行任务在等你选窗时，也可以按它显示的顺序说「第二个」。遇到同名窗口时用序号区分。

按 **Ctrl + S** 可以保存常用要求。在 **＋ → 更多 → 任务库** 选好任务后，载入只会填入输入框。替换已有草稿后可按 **Ctrl + Z** 还原。

## 语音与浮窗

| 想做什么 | 怎么用 |
| --- | --- |
| 说一句并提交 | 主面板输入框为空时按住 **F8** 说话，松开后完成转写。已有草稿或说话时切离面板，可先核对留下的文字。 |
| 先转成草稿 | 点 **＋ → 听写草稿**，转写后可修改再发送。也可在语音设置里打开全局听写，按住 **Ctrl + Alt + 空格** 使用。听写中按 **Esc** 可取消。 |
| 用浮窗发任务 | 点 **＋ → 浮窗** 或在主面板按 **F9**。空闲时点 **说话** 或按 **F8** 开始持续对话。也可打字后点 **执行** 或按 **Ctrl + Enter**。浮窗聚焦时按 **F9** 收起。 |

### 持续对话

点 **说话** 开始持续对话，无需一直按键。常驻浮条显示收音、音频去向、当前动作和回执。收音时整条浮条随输入强弱变化。默认不限请求次数。在 **设置 → 语音输入 → 更多语音设置** 中可改成每次对话 20、50、100 或 200 次，意图判断和每轮任务规划分别计数。

在 **设置 → 快捷键与操作** 选择一个全局快捷键，将 **按键时** 设为 **开始或结束说话**。在其他应用中按一次即可开始说任务。再按一次或说「结束对话」即可关闭麦克风。

- 点 **静音** 或 **恢复收音**，也可在浮条聚焦时按 **Ctrl + D**。点 **打字** 或按 **F9** 可展开输入。
- 点 **停止** 或说「停止」会打断本轮任务。会话保持开启，可接着说下一句。
- 出现操作确认时，按浮条提示说「允许本次操作」或「拒绝本次请求」。模型访问确认用「允许并开始」。需要核对画面或编辑内容时，在主面板确认，也可以直接说「拒绝本次请求」。这些确认语句在本机处理，当时的音频不会发送到实时语音服务。
- 点浮条的结束按钮或说「结束对话」可结束会话与收音。连按两次 **Esc** 会停止所有任务。Windows 锁屏或休眠也会中断会话。

**设置 → 语音输入 → 说话时的音频** 可选 **自动** 或 **仅在本机转写**。自动模式取决于当前模型连接。

通过 **设置 → 语音输入 → 模型与 API 密钥** 打开当前连接的配置。实时语音使用同一个官方服务商的 API 密钥和代理设置，文字任务仍用你选的模型。点 **说话** 开始后，浮条显示 **实时连接中**、**实时已就绪** 或 **音频 → 服务商**。就绪表示已连通并在等说话，箭头表示当前这句话的音频送往该服务。**本机转写 · 实时不可用** 表示连接失败后已回退。设置里的 **本机增强听写已就绪** 显示的是本机识别器状态。

| 模型连接 | 语音路径 |
| --- | --- |
| Google Gemini 官方接口、有效密钥格式 | Gemini 4 Live，模型 ID 为 `gemini-4-live` |
| OpenAI 官方接口、有效密钥格式 | `gpt-realtime-2.1` |
| 其他服务、普通自定义网关或只在本机转写 | 用本机的识别器转成文字，再交给所选模型 |

在实时语音路径上，模型可以边听边识别。程序能根据中间结果提前找候选窗口，等本轮意图确定后才读取目标或发出操作。新发音会先在本机阻挡待发动作，识别到停止词或明确改口后丢弃过时计划。连接失败时退回可用的本机转写。已经发往服务的音频无法收回。仅在本机转写时，文字仍可能发给所选模型。

语音服务的可用性、免费额度和付费条件由供应商决定。开启收音期间，旁人的谈话也可能被识别和发送。程序可带上最近三条要求理解指代。模型暂时无法处理时，可以继续说下一句。麦克风中断后会尝试恢复，收音不可用时可以直接在浮条打字。

增强语音和软件更新从 GitHub 下载时会沿用 Windows 系统网络设置，无需另填代理地址。下载不会携带模型密钥。

听写会自动优先使用 Windows 中文识别。未安装中文识别时可使用已装的增强语音。需要中英混说时，在 **＋ → 语音设置** 中点 **在线安装增强语音**。如果系统中文听写可用，安装按钮和 **离线导入** 都在 **更多语音设置** 中。可同时导入两个原包，或导入兼容的语音 ZIP。核验后选 **中英混合 · 本机增强** 并保存。 [引擎原包](https://github.com/k2-fsa/sherpa-onnx/releases/download/v2.0.4/sherpa-onnx-v2.0.4-win-x64-shared-MT-Release-no-tts-lib.tar.bz2) · [模型原包](https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-x-asr-160ms-streaming-zipformer-transducer-zh-en-punct-int8-2026-06-05.tar.bz2)

程序会按最近使用频率和内存压力自动管理增强语音模型。活跃会话优先保持可用，闲置时会释放资源。模型留在内存中只为下一次转写省去加载时间。诊断日志不保存录音。

## 本机查看和共享

- **本机查看**可用 **+ → 更多 → 查看窗口** 或 **Ctrl + R**，查看预览和识别文字。**持续观察**在本机刷新同一窗口。需要细节时，可在预览上按住 **Shift** 拖出选区。
- **只看下一步**在 **+ → 更多** 里打开。可以先看模型建议再自行决定怎么做，请求仍可能计费。
- **桌面讲解**在 **+ → 更多** 里打开。选窗口或显示器并拖出选区，可先在本机看。发给模型前点 **核对讲解范围**，核对画面、问题和服务，再选 **只发这一张**。需要随画面变化补图时另行确认。
- **实时协作**在浮窗里打开。需兼容的实时服务，画面、画面跟随、语音直传和语音附图各自确认。允许语音直传后，还要点 **语音直传** 才开始把音频发到该服务。失焦、静音或停止会结束这次收音。点 **断开实时协作** 或收起浮窗可结束连接。实际操作仍须确认。
- **MCP** 可按 **Ctrl + K** 搜索。收到请求时，核对当前应用并点 **允许共享此窗口**。客户端可按需读取此窗口控件、画面和识别文字，也可能转发给模型。单步或整批操作仍须确认。点 **停止共享** 可撤回，闲置五分钟也会结束。 [MCP 接入指南](mcp.md)

自动选窗时，模型可先收到任务文字以理解要求，窗口列表留在本机。进入任务后，所选服务可收到控件信息、操作摘要、任务偏好，以及必要的窗口画面和识别文字。外部服务可能收费，也可能留存收到的内容。请避开密码、短信和邮箱验证码、支付信息和私密通知。共用屏幕时可在 **设置 → 回复与显示** 选择 **仅显示任务状态** 或关闭任务回复弹窗。

首次使用需密钥的内置云服务预设时，点 **加密保存并继续** 即可在本机记住连接。首次连接时，展开 **更多选项** 可获取服务端模型、选择支持的速度档位和保存方式。已选的收费档位和费用提示会保持可见。没有预设的服务会直接显示 **获取模型**。之后可在 **模型与速度 → 更多选项** 选择仅本次使用、只记住模型，或用当前 Windows 账户加密保存模型和密钥。断开模型会清除当前连接。新写的两份设置备份会剔除模型列表和连接密钥。更早版本的加密文件可能含有旧设置。自定义接口须使用兼容的 Chat Completions 或 Responses 格式，填写模型 ID。网络设置参见[系统代理](#系统代理)。需要看画面时请选择支持图片的模型。

## 详细日志

**设置 → 详细日志** 提供英文预览、复制和导出。程序在本机最多保留最近 8,192 条事件，可点 **只看异常** 筛选预览。诊断信息包括操作和回读阶段、音频格式和采样计数、连接阶段和 HTTP 状态，以及耗时和错误码。日志不写入任务内容、窗口标题、截图、录音、文件路径、服务地址或凭证。

同一页的 **上传诊断日志** 默认关闭。开启后，只有新产生的诊断事件会上传。随事件发送的设备信息包括应用版本、Windows 版本和设备架构、处理器和主显卡的型号标识、逻辑处理器数量、内存容量、显示缩放和随机生成的安装标识。上传不包含任务内容、窗口标题、截图、音频、文件路径、服务地址或凭证。关闭后会取消当前上传并丢弃待发事件。已上传的记录保留 30 天。该选项只影响诊断上传，模型服务收到的数据见[本机查看和共享](#本机查看和共享)。

遇到异常可先看失败前最后一步。例如 HTTP 401 通常要检查密钥和接口权限，429 可能来自额度或频率限制，0x80070020 表示文件被其他进程占用。若日志显示动作已发出、尚未读回，请先核对应用里的实际结果。

## 常见问题

| 遇到的问题 | 先检查什么 |
| --- | --- |
| 找不到窗口或操作无响应 | 在任务里说出应用或文档名，或先还原窗口。有多个同名窗口时，可进一步指定文档。某些自绘界面、高权限窗口和受保护内容可能无法读取或操作。 |
| 画面为空或文字识别不完整 | 检查目标是否最小化、内容是否受保护，以及是否装了对应的 Windows 文字识别语言包。 |
| 听写失败或转写有误 | 检查 Windows 麦克风权限、托盘静音状态、听写语言和其他任务是否正在收音。提交前核对地名、数字和否定词。 |
| 模型列表或请求连接失败 | 核对地址、服务商勾选项和 Windows 代理，检查网络、证书和系统时间。代理要求登录时，请先在系统或受信任的代理软件中配置可用连接。 |
| 模型报错、限速或操作结果不清楚 | 核对连接、模型和用量。动作可能已发出时，先查看目标窗口，再提交剩余要求。 |

## 更新

打开 **设置 → 软件更新 → 检查更新**。安装版默认自动检查 GitHub 稳定版，便携版可主动开启。应用验证发布清单签名，并核对下载的安装包大小与 SHA-256。下载和安装前会请你确认。

安装版点击 **更新并重新打开** 后，安装器会强制关闭此安装的窗口及 MCP、语音后台进程，更新后重新打开。已保存的设置可继续使用，请先保存草稿；重启会清除未保存草稿和临时密钥。旧版若提示此安装正在使用，请直接下载并运行新版安装包。便携版从发布页下载新版 ZIP 并完整解压到新目录。想改用当前用户安装版时，可点 **下载并打开安装包**。 [安装与维护](../setup/README.md) · [便携版说明](portable.md)

## English

### Run and stop a task

Open the app you want to use, then type a request and press **Enter** or select **Speak**. You can name the app or document in the request. The main panel can move to the top of the screen while the task runs. It shows the current action, results, and Stop together and returns when the task finishes or is interrupted. When the panel asks a question, answer by voice, choose an option, or type. **Settings → Replies and display** lets you reduce motion.

- **Use visible page controls in Edge or Chrome.** For example, ask to search for a channel from the current page. The assistant prefers the site's search fields, menus, and visible results. It can use ordinary browser search when needed. A direct URL is used when you provide or explicitly request the exact address, or when the full address is verified in the current page. When looking for the earliest post, ask for the oldest by publication date. For visible graphical human verification, the assistant can select objects in order, drag a slider, confirm the result, and continue the original task. This requires window-image and pointer permissions plus an image-capable model. Recognition and success depend on the model and site; the task pauses when its attempt limit is reached. SMS/email codes and account multi-factor authentication still need your input.
- **Take another look if the page changes.** When controls provide too little information, the assistant can locate items from the selected window's image. It can take up to three routes including the original attempt and reports the reason in the top bar if it cannot continue. If an action may have been sent, it checks the outcome before trying another method.
- **Watch for the screen border.** It marks brief, authorized foreground control. Ordinary mouse and keyboard input is temporarily blocked until the action ends, the target loses focus, or the control period expires. Press and release **Esc** twice in quick succession to interrupt control and restore input. Already dispatched actions may still take effect. Check the target window before repeating an action if the result is unclear.

### Detailed logs and diagnostic uploads

Open **Settings → Detailed logs** to view, copy, or export an English diagnostic log. The local log keeps up to 8,192 recent events, including action and readback stages, audio format and sample counts, connection stages and HTTP status, timing, and error codes.

**Upload diagnostic logs** is off by default. If you enable it, only new diagnostic events are uploaded along with the app version, Windows build and device architecture, CPU and primary GPU model identifiers, logical processor count, memory capacity, display scaling, and a randomly generated installation ID. The logs and uploads exclude task content, window titles, screenshots, audio, file paths, service addresses, and credentials. Turning uploads off cancels the current upload and discards pending events. Uploaded records are kept for 30 days. The switch controls diagnostics only. Your selected model service can still receive your requests and the window information needed for the task.

[Back to setup](../setup/README.md#english) · [Portable edition](portable.md#english) · [Release notes](../RELEASE.md#english)
