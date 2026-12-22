# RCEasyControl

**让一个窗口在后台工作，鼠标留给你。** 选中 Windows 应用，说出或写下要做的事。先看步骤，确认后执行，再读回结果。遇到不熟悉的界面，也可以只让它指出位置。

Run a task in a selected Windows window, check the result, or get a visual guide. Keep your mouse available while supported controls work in the background.

[下载 / Releases](https://github.com/RulerCor/RCEasyControl/releases)　[使用指南](docs/guide.md)　[MCP](docs/mcp.md)　[RCG API](docs/rcg-api.md)　[性能实测](docs/performance.md)　[构建](docs/build.md)　[English](#quick-start)

![RCEasyControl 在 Windows 后台核对任务](assets/cover.jpg)

## 第一次使用

Windows 10 2004 或更新的 x64 系统、Windows 11 x64，需 .NET Framework 4.8。界面使用简体中文。安装包未做代码签名，请核对同版 SHA-256 清单。下载页列出已发布版本，本文档对应 1.1.0 源码。

1. 运行安装包，或完整解压便携包后启动 `RCEasyControl.exe`。点 **试跑离线示例**。独立的练习窗口会收到「上海」、执行查询，程序读回「已查询 上海」。此过程可离线完成。
2. 保持练习窗口打开且未最小化。在主面板选中「行程查询」，选择 **后台** 与 **本地指令**，按 **Ctrl + R** 读窗。选中草稿全文，按住 **F8** 说「在目的地输入杭州，然后点击查询，然后等待出现已查询杭州」。松开后核对地名、数字和动作。也可直接输入下方三行。
3. 保留 **仅演练**，按 **Ctrl + Enter** 查看计划。要实际执行，取消勾选后再次运行，核对目标和动作再允许。**停止任务**或在 1 秒内连按两次 **Esc** 可取消后续工作。已经投递的操作可能完成，结果不明时先重新读取。

```text
在「目的地」输入 杭州
点击 查询
等待出现 已查询 杭州
```

## 选择合适的工作方式

| 目标 | 使用方法 |
| --- | --- |
| 继续用自己的鼠标 | 默认 **后台** 只向能定向操作的控件或窗口发送消息。允许被遮挡，请勿最小化。应用本身仍可能弹窗或切到前台。 |
| 处理需要焦点的控件 | **自动** 先尝试后台，有需要时等你确认并手动切回。**前台** 提供辅助功能操作。失焦或检测到你接管时停止这次协作。 |
| 学习软件 | 选 **引导** 或按 **F9 → 指给我看**。在预览或目标上查看标记，再自己操作。箭头、画笔、方框和便签都可以撤回。 |
| 说完改变主意 | **F9** 打开协作浮窗，可说话、打字和改口。在本地练习窗问「查询按钮在哪」，点 **指给我看**。再说「帮我点它」，点 **帮我做** 核对动作。浮窗里 **帮我做** 和 Ctrl + Enter 请求实际操作。只想演练本地指令时点 **演练这份草稿**。普通模型的「继续上次」会列出准备沿用的文字。 |
| 同时处理多个任务 | **Ctrl + N** 新建任务，最多六个任务窗。同一实例内，同一目标的操作排队。需要前台的任务轮流操作。 |
| 放大细节和等结果 | 勾选 **附带画面**，读取后框选局部，可选本机 OCR。**持续观察** 只在本机更新。画面操作需要单独开启并逐次核对落点。 |
| 查看一块屏幕 | 点 **桌面讲解**，用 Windows 选择器选择窗口或显示器。先本机预览或识字，拖动框选。对外提问需另行核对范围与服务。此入口只有读图与文字指引。 |
| 查找或复用 | **Ctrl + K** 查找窗口、功能和已保存任务，**Ctrl + S** 存入任务库。设置可指定全局快捷键，选用直接唤起当前应用旁的浮窗。 |
| 连接模型客户端 | 在 **接入 Codex** 检查路径、登记此副本或复制客户端配置。重启客户端后，在本机选择目标和授权。见 [11 个 MCP 工具](docs/mcp.md)。 |

## 画面、语音与权限

- 本地指令、Windows 识字和本机听写可以离线使用。可选中英增强语音需在设置中另行安装或导入。预热只加载模型。语音容易混淆同音词、数字和否定句，执行前请检查草稿。
- 独立模型任务、MCP 和实时服务会把相应的已授权资料交给接收方。MCP 的读取请求可在共享权限内取得控件、画面或识别文字。操作另行确认。实时语音直传需要单独允许并手动开始。实时讲解可选发送一张或在画面变化时补发。外部服务可能计费并留存内容。整屏和选区图可能包含通知、账户和密码，先隐藏敏感内容。
- 用户界面、语音、标准采集、安装器、公开头文件及测试均提供源码。可选的 **RCG API（RC Graphics API）** 加速实现只分发二进制。移除可选 DLL 或设置 `RCEASYCONTROL_CAPTURE=standard` 可使用标准采集。参阅 [接口、示例与生命周期](docs/rcg-api.md)。
- 无法验证目标、控件或画面时会中止相应操作。密码控件、受保护内容、权限差异、应用重绘和自绘组件都会限制兼容性。标注和模型回答可能有误。

## Quick start

Use x64 Windows 10 version 2004 or later or Windows 11 with .NET Framework 4.8. The interface is in Simplified Chinese. Verify the checksum for your version before running an unsigned package. The [Releases page](https://github.com/RulerCor/RCEasyControl/releases) lists published downloads.

1. Run Setup or extract the entire portable ZIP. Start `RCEasyControl.exe` and select **试跑离线示例** for an offline fill, click and readback in a practice window.
2. On the main panel, select the restored practice window, **后台** (background) and **本地指令** (local commands). Press **Ctrl + R** to read the target. Hold **F8** in the main panel for local dictation. Review the draft, especially names, negation and numbers. Press **F9** to open the companion for voice, text, guidance or a reviewed action.
3. On the main panel, keep **仅演练** checked and press **Ctrl + Enter** to rehearse. To request a real operation from the main panel, clear **仅演练** and run the task again for review. In the companion choose **演练这份草稿** to rehearse. **Ctrl + Enter** in the companion requests a real action for review. Use **停止任务** or press **Esc** twice within one second to stop further steps. Recheck the result before retrying a delivered action.
4. **Ctrl + K** finds tools and windows. **Ctrl + N** creates a task for another target, up to six panels. A background target can be covered but must remain restored. Applications can still raise windows.
5. **桌面讲解** opens the Windows picker for a read-only view. You can crop and read locally. Review the exact region and destination before sending any image. Notifications and secrets in the selected area may be visible. External services may retain data and charge for usage.

See the [guide](docs/guide.md), [MCP client guide](docs/mcp.md#client-guide), [build instructions](docs/build.md) and [installer documentation](setup/README.md). The standard build works without the optional closed-source graphics DLL. The optional voice model is installed separately.
