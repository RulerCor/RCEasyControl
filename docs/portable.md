# RCEasyControl 1.1.0 · Windows x64

让选中的窗口在后台工作。按住说话，松开检查，再允许填写或点击。

## 快速上手

1. 使用 Windows 10 2004 或更新版本、Windows 11 的 x64 电脑，需要 .NET Framework 4.8。便携版请先完整解压到本机目录，双击 `RCEasyControl.exe`。安装版可从开始菜单打开。
2. 点 **试跑离线示例**。它会打开练习窗口，填写「上海」，点击「查询」，核对结果。无需网络、模型或麦克风。
3. 保持练习窗口打开且未最小化。在主面板选中「行程查询」，选择 **后台** 与 **本地指令**，按 **Ctrl + R** 读窗。选中草稿全文，按住 **F8** 说「把目的地填成杭州，点一下查询，等到出现已查询杭州」。松开后核对文字。也可以直接用下面三行替换草稿。
4. 勾选 **仅演练**，按 **Ctrl + Enter** 预览。取消勾选，再按一次，核对目标和步骤后允许实际操作。在运行中按两次 **Esc** 可停止后续步骤。已经发出的动作可能仍会完成。

```text
在「目的地」输入 杭州
点击 查询
等待出现 已查询 杭州
```

**常用操作**　Ctrl + K 查找，Ctrl + R 读窗，Ctrl + J 整理口语，Ctrl + S 保存任务，Ctrl + N 新建任务。最多六个任务窗。默认仅后台操作，兼容性取决于应用。填写会替换原有内容。先用测试数据演练。

**语音**　默认使用 Windows 桌面语音识别器。增强中英听写可从「设置」在线安装，或选择两个上游原包离线导入。长句请用 F8 按住说完，特别留意否定、数字和同音词。语音识别在本机运行。

**语音协作**　选窗后按 F9，点「连续说话」可分句听写，单独说「撤回上一句」或「结束语音协作」。在浮窗可先问「查询按钮在哪」，点「指给我看」查看引导。要把问题交给实时模型时，需要另行连接、授权和核对。语音直传需要单独授权，连上后手动开始，收录的音频会发给所选服务。

**看画面**　勾选「附带画面」后重新读窗。按住 Shift 拖动可看高清局部。「持续观察」在本机更新。「桌面讲解」使用 Windows 选择器，可选窗口或屏幕并框选。先核对图片和服务再发问，通知、密码和账号可能出现在截图中。外部服务可能收费和留存资料。

**Codex**　点「接入 Codex → 检查接入状态」，核对路径，再点「连接此副本」。也可运行同目录的 `Connect-Codex.cmd`。更改后重启 Codex 或新建 CLI 会话。卸载或移动程序前先停止共享，再移除本副本的连接。MCP 客户端可按共享权限读取控件、画面或识别文字，请先核对接收方及授权内容。不要共享敏感窗口。

**文件**　保留标准采集 DLL 与主程序。在启动终端设置 `$env:RCEASYCONTROL_CAPTURE = 'standard'` 可停用可选的 RCG API（RC Graphics API）闭源加速模块。设置和任务保存在 `%LOCALAPPDATA%\RCEasyControl`，便携版也使用此目录。卸载保留用户数据。

## Quick start

Use x64 Windows 10 version 2004 or later, or Windows 11, with .NET Framework 4.8. Extract the entire portable ZIP before starting `RCEasyControl.exe`, or launch the installed app from the Start menu. The interface is in Simplified Chinese.

1. Select **试跑离线示例** for an offline fill, click and result check. The practice window uses fictional data.
2. On the main panel, select the restored practice window, **后台** (background) and **本地指令** (local commands). Press **Ctrl + R** to read the window. Replace the draft with the three lines above or hold **F8** in the main panel to dictate. Review the text, particularly names and negation. Optional bilingual voice is available in **设置**. Recognition runs locally.
3. Rehearse with **仅演练** checked and **Ctrl + Enter**. Uncheck it and run again to review and approve. Press **Esc** twice during execution to stop future steps. A delivered action may still complete.
4. **Ctrl + K** searches, **Ctrl + R** reads, **Ctrl + J** converts speech to steps, **Ctrl + S** saves and **Ctrl + N** opens another task. Up to six tasks can work on different windows. Support varies by app. Text entry replaces the field.
5. Open **接入 Codex → 检查接入状态**, review both paths and select **连接此副本**, or use `Connect-Codex.cmd`. Restart Codex or open a fresh CLI session. Before moving or uninstalling the app, stop any active share and remove this copy's registration. An MCP client may request controls, images or recognized text within the granted scope.

Press **F9** for the companion. The floating panel offers guidance, action review and local multi-utterance dictation. Direct audio to a realtime service requires a separate grant and manual start. **桌面讲解** opens the Windows picker for a read-only view. Check the crop and destination before sharing. Protected or minimized apps may be unavailable. External services can retain material and charge for it. The optional RCG API graphics module is distributed as a binary.

Keep the standard capture DLL next to the EXE. Launch with `RCEASYCONTROL_CAPTURE=standard` to disable the optional closed-source graphics module. Both builds keep settings and tasks in `%LOCALAPPDATA%\RCEasyControl`. Uninstall retains these data.

[仓库 / Repository](https://github.com/RulerCor/RCEasyControl) · [已发布版本 / Releases](https://github.com/RulerCor/RCEasyControl/releases)　请按版本核对文件。 / Match downloads and checksums to your version.

© RulerCor
