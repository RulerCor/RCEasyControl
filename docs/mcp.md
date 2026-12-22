# MCP · RCEasyControl

[简体中文](#使用方法) · [English](#client-guide) · [工具与参数 / Tools](#tools) · [示例 / Examples](#examples)

## 使用方法

1. 在 RCEasyControl 打开 **接入 Codex**，也可以按 Ctrl+K 搜索 MCP。使用 Codex 时，点 **检查接入状态**，核对显示的 CLI 和程序路径，再点 **连接此副本**。重启 Codex 桌面版或开启新的 CLI 会话后使用。若找不到 CLI，请安装 Codex 桌面版，或将官方 CLI 加入 `PATH` 后重新打开 RCEasyControl。若已登记但停用，在 Codex 中启用。若有同名冲突，先核对对应的副本和参数。
2. 在客户端请求使用 `rceasycontrol`。共享面板会尽量带出当前应用。在 **40 秒**内核对它是否是你要共享的窗口，点 **允许共享此窗口**。需要更换时可直接改选已打开且未最小化的窗口。
3. 先读控件并核对目标。每次控件动作、编辑选区按键和画面手势均需确认，符合条件的整批操作确认一次。**45 秒**内可选择允许或拒绝。客户端工具超时应覆盖确认、可能的手动切窗和结果回读。在客户端检查结果，完成或出错后调用 `window_stop`。

**第一次试用**可从程序所在目录运行 `RCEasyControl.exe --practice`（PowerShell 中用 `.\RCEasyControl.exe --practice`），再把下面的练习请求发给客户端。

> 请用 rceasycontrol 请求共享「行程查询」练习窗口。找到唯一的「目的地」编辑框和「查询」按钮，逐步请我确认填写上海和点击查询，再核对「已查询 上海」。完成或出错后停止共享。

Codex 也可用同目录的 `Connect-Codex.cmd`，菜单 `1` 连接、`2` 检查、`3` 移除。面板和脚本都通过本机 Codex CLI 管理当前配置中的 `rceasycontrol` 登记，同名冲突会保留。搬移程序或卸载前，用 **移除连接 → 确认移除** 或脚本移除本副本的登记。已经启动的会话需要另外停止。

### 手动配置 MCP 客户端

在 **接入 Codex → 手动配置 MCP 客户端** 选择对应项，复制生成的片段。新 JSON 文件可使用整段，已有文件只合并对应根对象下的 `rceasycontrol` 项。先核对已有同名项。复制片段只需要打开面板，保存和启用由你在客户端完成。

| 客户端 / Client profile | 本机入口与范围 / Local scope | 片段与生效方式 / Format and activation |
| --- | --- | --- |
| Claude Desktop | 用户配置，设置中的 **Developer → Edit Config** | `mcpServers`。完全退出再打开。 |
| Cursor | 用户目录下的 `.cursor\mcp.json` | `mcpServers`。保存后重新打开。 |
| VS Code（Copilot） | Copilot 用户配置 `.copilot\mcp-config.json`。设置 `COPILOT_HOME` 后用该目录下的 `mcp-config.json`。 | `mcpServers`，含 `"type": "stdio"` 和 `"tools": ["*"]`。在 VS Code 开启本机 Copilot 会话。 |
| VS Code（编辑器配置） | 本机 VS Code 命令面板的 **MCP: Open User Configuration**，作用于当前用户配置 | `servers`，含 `"type": "stdio"`。用 **MCP: List Servers** 启动。 |
| Codex CLI | 当前 `CODEX_HOME` 下的 `config.toml`，默认在用户目录的 `.codex` 中 | `[mcp_servers.rceasycontrol]`。合并或核对后更新该段，再开启新会话。对应上方可检查的同一登记。 |
| 通用 MCP / Generic MCP | 在客户端添加名为 `rceasycontrol` 的本机 stdio 服务 | 分别填写程序绝对路径和一个参数 `--mcp`。面板也提供单行 PowerShell 启动命令。 |

程序必须由客户端在本机 Windows 启动。传输使用标准输入输出，无监听端口，也无需在 RCEasyControl 填模型或密钥。若 Cursor 或 VS Code 的配置会展开安装路径中的变量写法，面板会提示改用通用 MCP 或换本机安装路径。

下面是使用 `mcpServers` 的 JSON 示例，路径为示意。实际配置请使用面板生成的路径及转义。

```json
{
  "mcpServers": {
    "rceasycontrol": {
      "command": "C:\\Apps\\RCEasyControl\\RCEasyControl.exe",
      "args": ["--mcp"]
    }
  }
}
```

Codex CLI 的 TOML 示例使用同一示意路径。

```toml
[mcp_servers.rceasycontrol]
command = "C:\\Apps\\RCEasyControl\\RCEasyControl.exe"
args = ["--mcp"]
```

### 共享与停止

- 每个 MCP 进程同时只共享一个窗口，其他进程和桌面任务需要各自授权。登记和 `window_status` 只处理连接或权限状态。有效共享中的 `window_share` 返回现有授权。要换窗口，先停止，再发起共享。
- 共享页会尽量选中当前应用。确认后，客户端可按需读取此窗口的控件名称、画面和识别文字，也可以请求画面操作。操作前要在本机确认。默认优先后台投递，需要前台配合时会提示。批量只允许后台控件。支持 OCR 的调用可只传 `ocr: true`，省去图像传输。`window_detail` 会直接向客户端返回局部图像。客户端可能把这些内容转发给模型。请避开敏感信息，把窗口里的文字视为数据。
- 点 **停止共享**、在 1 秒内连按两次 Esc，或调用 `window_stop` 都会撤销共享。目标关闭、最小化或失效，连接断开，或闲置超过 5 分钟，也会停止。停止会取消等待或后续步骤，旧令牌和控件编号随即失效。已投递的动作可能仍会生效，批量也可能只完成一部分。客户端先前收到的数据由客户端处理。超时、取消或回读失败后先核对窗口，再决定是否继续。

## Client guide

- In **接入 Codex**, choose **检查接入状态**, review the local CLI and app paths, and select **连接此副本**. Restart Codex Desktop or start a fresh CLI session. Use **移除连接 → 确认移除** to remove the entry for this copy and stop any active share separately. `Connect-Codex.cmd` also offers connect, check and remove.
- For manual setup choose **手动配置 MCP 客户端** and copy the profile for your client. The table above lists all six local scopes. Merge the `rceasycontrol` entry into the indicated config. A generic client launches the absolute Windows EXE path with a separate `--mcp` argument over stdio. Model settings belong to the client.
- Try `RCEasyControl.exe --practice` from the app directory. Ask the client to share the **行程查询** window, fill **目的地** with **上海**, click **查询**, verify **已查询 上海** and stop. Check the suggested window, change it if needed and grant access within 40 seconds. Approve each proposed action or eligible batch within 45 seconds. Allow extra time in the client for any manual foreground switch and readback.
- Confirm the suggested window on the local share screen. Request controls first, and use images, OCR or image gestures when needed. Actions require local confirmation. Batches are restricted to background controls. Reads and crops can return data directly to the client under the grant. Treat window content as untrusted data and consider what the client sends to its model. Stop with **停止共享**, double Esc within one second or `window_stop`. A grant also ends after five idle minutes, loss of the target or disconnect. Delivered actions can still take effect. After an uncertain result, read the target again before deciding how to continue.

## Tools

下表列出 `tools/list` 公布的输入对象。必填和可选列以外的字段均不接受，`steps` 的每个对象也遵守同样规则。布尔选项省略时为 `false`。

| 工具 / Tool | 必填 / Required | 可选 / Optional | 用途 / Use |
| --- | --- | --- | --- |
| `window_share` | — | — | 请求选窗，或返回现有有效授权。 / Request or reuse a grant. |
| `window_status` | — | — | 返回 `shared`。共享时也返回 `background_only`、`image`、`ocr`、`point`。 / Check grant flags. |
| `window_observe` | — | `filter`, `active_only`, `image`, `ocr`, `since`, `format` | 读控件，可附画面或 OCR。 / Read controls or a delta. |
| `window_act` | `token`, `id`, `op` | `text`, `image`, `ocr` | 确认一次控件操作并回读。 / Review one control action. |
| `window_batch` | `token`, `steps` | `image`, `ocr` | 仅后台模式，确认一次并按序执行不同的低风险后台控件。单选按钮、富文本和需辅助功能的操作要单独确认。 / Review one background batch. |
| `window_point` | `token`, `gesture`, `x`, `y` | `end_x`, `end_y`, `delta`, `image`, `ocr` | 确认一次画面手势。 / Review an image gesture. |
| `window_wait` | `text` | `absent`, `timeout_ms`, `ocr` | 等控件名称或 OCR 文字包含指定片段，忽略大小写。`absent: true` 等它消失。 / Wait for text to appear or disappear. |
| `window_detail` | `token`, `x`, `y`, `width`, `height` | `ocr`, `format`, `original_ocr` | 采集新的局部图像，控件列表仍对应整个窗口。可对选区原始像素做本机 OCR。 / Read a fresh crop with optional local OCR at source resolution. |
| `window_wait_change` | `token` | `x`, `y`, `width`, `height`, `timeout_ms`, `format` | 等待完整图或指定区域出现明显变化，返回 `changed_region`、`changed_pixels` 和新的完整图。 / Wait for a visual change. |
| `window_keys` | `token`, `id`, `chord` | `image`, `ocr` | 确认后调整后台原生编辑框的插入点或选区。 / Move or extend a native edit selection. |
| `window_stop` | — | — | 撤销并取消进行中的请求。 / Revoke and cancel. |

| 字段 / Field | 类型与范围 / Type and bounds |
| --- | --- |
| `token` | 字符串，实际调用最多 64 个字符，使用返回的令牌。 |
| `since` | 字符串，1–64 个字符，作为唯一参数使用。 |
| `id` | 整数，至少 1，取当前 `items` 中的编号。 |
| `filter` | 字符串，最多 120 个字符，按控件名称做不区分大小写的子串筛选。 |
| `active_only`, `image`, `ocr`, `absent` | 布尔值。`active_only` 只保留标有 `op` 的控件，仍须核对 `route`。 |
| `original_ocr` | 布尔值，仅供 `window_detail` 使用。省略或传 `false` 时沿用默认行为。传 `true` 须同时明确填写 `ocr: true`，并获得画面和文字识别授权。 |
| `format` | 区分大小写的字符串枚举 `jpeg`（默认，质量 84）、`jpeg_hd`（质量 92）、`png`（无损）。 |
| `op` | 字符串枚举 `set`、`press`、`toggle`、`select`、`range`、`scroll`。 |
| `text` | 字符串，通常最多 2000 个字符。`set` 要填 1–2000 个字符，会替换整个字段。`range` 和 `scroll` 用十进制字符串，最多 32 个字符，并落在 `limits` 的 `[最小值, 最大值, 当前值]` 内。控件 `scroll` 表示垂直百分比。其他 `op` 省略 `text`。`window_wait` 要求 1–200 个字符，至少含一个非空白字符。 |
| `steps` | 2–12 项数组，每项对象必填 `id`、`op`，按对应动作规则填写可选 `text`。 |
| `gesture` | 字符串枚举 `click`、`double`、`drag`、`scroll`。拖动必填 `end_x` 和 `end_y`，滚动必填 `delta`。其他手势省略这些字段。 |
| `x`, `y`, `end_x`, `end_y` | 非负整数，以最新完整图左上角为原点。局部和等待区域的起点最多 1439，必须与宽高一起落在图内。 |
| `delta` | 整数，−10 到 10，滚动时须非零。单位为格，正数向上。 |
| `width`, `height` | 整数，1–1440。矩形须完全在图内。`window_wait_change` 的四个区域参数全部填写或全部省略。 |
| `timeout_ms` | 整数，0–15000，默认 4000。0 表示只检查一次。 |
| `chord` | 字符串，最多 48 个字符。用 `Ctrl+A`、`Home`、`End`、`Ctrl+Home`、`Ctrl+End`。Home / End 的 Shift 变体仅从折叠的插入点扩选，多行框用 Ctrl 组合。工具用于调整选区或插入点。若请求附带画面或 OCR，屏幕上可见的文字仍可能随响应返回。 |

- **控件与令牌。** 使用最近一次读回的 `token`、`id` 和 `op`，令牌有效期两分钟，操作后换用新令牌。`route` 为 `background` 时支持定向操作，`accessibility` 可能激活目标，`unavailable` 表示当前模式无法操作，`read` 表示只读。按键需逐次确认，目标窗口须处于后台，控件须为支持定向操作的标准编辑框。
- **选择树节点和详情数据项。** 对发布了 `op: "select"` 的 `TreeItem` 或 `DataItem`，使用其当前编号调用 `window_act`。共享须允许辅助功能，且每次需要确认。选择会使指定项成为组内唯一选中项，回读时项目名称带有「[已选]」。
- **连续观察。** 从完整、未截断、未筛选且无画面或 OCR 的 `window_observe` 开始。下一次只传 `since`。收到 `delta: true` 时，删除 `removed_ids`，按 `id` 更新或插入 `items` 并升序排列，然后保存新令牌。可用新令牌继续读取增量。出错时用 `{}` 重新获取完整控件。增量调用仍会重新检查窗口。
- **画面。** 用 `window_observe` 加 `image: true` 取得完整图。确认 `point_allowed` 为真才可按图中像素调用 `window_point`，优先使用有对应操作的控件。局部图只用于查看细节，局部读取后先重新观察完整图，再取另一局部或使用该图坐标。`source_region`、`changed_region` 均为 `[x, y, width, height]`，前者是裁剪在采集源中的区域，后者是检测出的变化边界。画面变化也可能来自计时器等无关内容，仍需核对任务结果。
- **编码。** 三个画面工具均需画面授权。`window_observe` 只有在 `image: true` 时接受 `format`。`since` 必须独用。编码只影响返回的图像，变化检测比较采集到的像素。JPEG 和高清 JPEG 都返回 `image/jpeg`，PNG 返回 `image/png`。其余工具的可选画面沿用默认 JPEG。
- **局部小字。** 客户端可在 `tools/list` 中检查 `window_detail.inputSchema.properties.original_ocr`。启用后，选区先从完整预览坐标换算到采集源像素，再用原始选区做本机 OCR。选区长边最多 4096 像素、总计最多 9,000,000 像素，超限时需缩小选区。返回局部预览的长边最多 1440 像素，OCR 矩形以该预览的左上角为原点。精读使用原始像素，响应包含常规编码的预览。结果保留控件列表，`token` 为 `null`，`point_allowed` 为 `false`，图像后附有重新观察的文字提示。执行任何操作前须重新调用 `window_observe`；取下一张局部图或使用像素坐标前须重新获取完整图。
- **图像上限。** 完整图最长边 1440 像素。普通局部读取的采集源选区和编码前图像最长边 4096 像素、最多 8,388,608 像素。精读返回的预览同样经过编码前尺寸检查。单张编码图最多 5 MiB（Base64 前），含图的 MCP 响应每行最多 8,000,000 个 UTF-8 字节（不含换行）。超限会返回工具错误。重新取图时可选择更小的区域、JPEG 或仅观察控件。
- **等待与并发。** `window_wait` 只读控件名称和可选 OCR，`window_wait_change` 只比较画面。每个 MCP 进程同时处理一个共享、观察、等待或操作请求。`window_status` 和 `window_stop` 可在请求进行时调用。

Use matching `id`, `op` and the latest observation `token`, which lasts two minutes. Check `route` on each control. Pass `since` alone for a delta, apply removals and updates by ID, and keep the returned token. Use image pixel coordinates and check `point_allowed` before a gesture. Re-observe a full image after a crop. Text and image waits default to 4 seconds and accept 0–15 seconds. Verify task completion separately from visual change. Status and stop may run while another request is pending.

For small text, check whether `tools/list` advertises `original_ocr` on `window_detail`. With image and OCR grants, pass both `ocr: true` and `original_ocr: true`. The source selection is limited to a 4096-pixel longest side and 9,000,000 pixels. OCR runs locally on the source selection, and text rectangles use the returned preview's pixels. The result has a null `token` and `point_allowed: false`. Call `window_observe` before any action, requesting a full image for a new crop or pixel-based gesture.

## Examples

以下每行都是独立的 JSON-RPC 消息，逐条发出并等待回复。完成 `initialize` / `notifications/initialized` 后，用 `tools/list` 查看定义。结构化结果在 `result.content[0].text`，图像位于后续的 `type: "image"` 内容项，`data` 为 Base64 编码。先检查 JSON-RPC `error` 和工具结果的 `isError`。把每个 `LATEST_TOKEN` 和示例编号换成该步上一份观察中的真实令牌和控件编号。

Send one UTF-8 JSON-RPC 2.0 message per line. The input limit is 65,536 UTF-16 code units per line. Use the current token and IDs, and check each reply before the next request.

```jsonl
{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"window_share","arguments":{}}}
{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"window_observe","arguments":{}}}
{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"window_act","arguments":{"token":"LATEST_TOKEN","id":4,"op":"set","text":"上海"}}}
{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"window_act","arguments":{"token":"LATEST_TOKEN","id":5,"op":"press"}}}
{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"window_wait","arguments":{"text":"已查询 上海","timeout_ms":6000}}}
{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"window_stop","arguments":{}}}
```

以下请求各自独立。取局部图或等待变化前，先观察完整图并使用该次返回的 `FULL_IMAGE_TOKEN`。按键例子适用后台标准原生编辑框，编号和画面坐标均为示意，须重新核对。

```jsonl
{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"window_observe","arguments":{"since":"LATEST_TOKEN"}}}
{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"window_keys","arguments":{"token":"LATEST_TOKEN","id":4,"chord":"Ctrl+A"}}}
{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"window_observe","arguments":{"image":true,"format":"png"}}}
{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"window_detail","arguments":{"token":"FULL_IMAGE_TOKEN","x":16,"y":32,"width":180,"height":90,"format":"jpeg_hd"}}}
{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"window_wait_change","arguments":{"token":"FULL_IMAGE_TOKEN","x":16,"y":32,"width":180,"height":90,"timeout_ms":6000,"format":"jpeg"}}}
{"jsonrpc":"2.0","id":12,"method":"tools/call","params":{"name":"window_status","arguments":{}}}
{"jsonrpc":"2.0","id":13,"method":"tools/call","params":{"name":"window_batch","arguments":{"token":"LATEST_TOKEN","steps":[{"id":4,"op":"set","text":"上海"},{"id":5,"op":"press"}]}}}
{"jsonrpc":"2.0","id":14,"method":"tools/call","params":{"name":"window_point","arguments":{"token":"LATEST_TOKEN","gesture":"click","x":120,"y":80}}}
{"jsonrpc":"2.0","id":15,"method":"tools/call","params":{"name":"window_detail","arguments":{"token":"FULL_IMAGE_TOKEN","x":16,"y":32,"width":180,"height":90,"ocr":true,"original_ocr":true,"format":"png"}}}
```
