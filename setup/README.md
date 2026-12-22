# RCEasyControl Windows x64 Setup

[简体中文](#简体中文) · [English](#english)

## 简体中文

安装器是一个包含 WPF 界面、应用文件和卸载入口的 EXE，适用于安装了 .NET Framework 4.8 的 Windows 10 2004 或更高版本及 Windows 11 x64。安装使用当前用户权限。安装完成后可从开始菜单打开应用。

### 构建

构建需要 Visual Studio 2022 或 Build Tools 2022 的 MSBuild 和 Roslyn，以及 .NET Framework 4.8。先按[构建指南](../docs/build.md)编译 x64 应用并复制第三方声明，再从产品源码根目录运行以下命令。

```powershell
.\setup\build.ps1 -Payload .\bin `
    -OutFile .\dist\RCEasyControl-1.1.0-windows-x64-setup.exe -Version 1.1.0
```

`-Payload` 是存放应用文件的扁平目录。安装包只嵌入下列文件。

| 文件 | 要求 |
| --- | --- |
| `RCEasyControl.exe` | 必需 |
| `RCEasyControl.Capture.dll` | 必需，标准采集模块 |
| `RCEasyControl.Graphics.dll` | 可选，RCG API 图形加速模块。构建标准版时可省略 |
| `README.md` | 可选，应用说明 |
| `THIRD-PARTY-NOTICES.txt` | 随应用分发的第三方声明，放入载荷目录 |
| `Connect-Codex.cmd` | 可选，Codex 连接脚本 |

`-Version` 默认为 `1.1.0`。`-WorkDirectory` 可指定构建临时目录，默认使用 `-OutFile` 的父目录。`-OutFile` 必须位于载荷目录之外。
构建路径较深时，可给 `-WorkDirectory` 指定一个较短的本机目录。运行安装包前，请将 EXE 放在完整路径不超过 252 个字符的位置。

### 安装、维护和卸载

- 程序安装到 `%LOCALAPPDATA%\Programs\RCEasyControl`，并创建开始菜单快捷方式。桌面快捷方式在首次安装时默认关闭，更新和修复时默认沿用现有选择。
- 退出已安装的应用，并让 MCP 客户端结束使用该副本的会话，再运行新版本安装包进行更新，或运行同版本安装包进行修复。旧版安装包会拒绝覆盖新版。应用文件以所运行的包为准，有插件的包会安装或补齐插件，标准包会移除安装清单中登记的旧插件。
- 版本更新保留一个上一版快照。使用发行安装包中的「回滚」或 `--rollback` 可交换当前版和上一版，同时保留桌面快捷方式选择。
- 从 Windows「已安装的应用」或 `RCEasyControl-Uninstall.exe` 卸载。卸载会清理受管程序文件、快捷方式、卸载项和回滚快照。保留 `%LOCALAPPDATA%\RCEasyControl` 下的用户设置、已保存任务和已安装的增强语音包。使用 Codex 登记时，请先停止活动共享，再从「接入 Codex」移除此副本的登记。
- 安装器按清单中的 SHA-256 核对受管文件。文件被替换，或带插件的包遇到未经登记的同名插件时，相应操作会报告冲突。标准包会保留不在当前版和目标版清单中的同名插件。
- 安装事务、恢复记录和回滚快照支持超过 259 个字符的路径。为给 .NET Framework 启动时查找 `.config` 文件留出空间，已安装卸载器的完整路径最多为 252 个字符。所需的快捷方式路径最多为 259 个字符。路径超限时，安装器会指出相应路径并要求缩短目录。

```powershell
$setup = '.\dist\RCEasyControl-1.1.0-windows-x64-setup.exe'
(Start-Process $setup -WindowStyle Hidden -ArgumentList '--install --quiet --desktop' -Wait -PassThru).ExitCode
(Start-Process $setup -WindowStyle Hidden -ArgumentList '--rollback --quiet' -Wait -PassThru).ExitCode
(Start-Process $setup -WindowStyle Hidden -ArgumentList '--uninstall --quiet' -Wait -PassThru).ExitCode
```

发行 EXE 的默认操作是 `--install`，已安装的卸载 EXE 的默认操作是 `--uninstall`。`--desktop` 和 `--no-desktop` 仅适用于安装、更新和修复。静默退出码为 `0` 成功，`1` 操作失败，`2` 参数无效，`3` 文件被占用或安装操作正在进行，`4` 路径、归属或版本冲突。

### 隔离测试

```powershell
New-Item -ItemType Directory -Force .\setup-tests | Out-Null
.\setup\test.ps1 -Payload .\bin -WorkDirectory .\setup-tests
```

测试脚本从现有 x64 应用文件创建独立载荷。它覆盖有插件和无插件的安装、修复、更新、回滚、卸载、故障恢复和文件归属检查。载荷省略插件时，测试会生成用于比较文件内容的替身。单独测试安装器时，可在 `--quiet` 后附加 `--test-root "<已存在的本机绝对路径>"`。安装文件、快捷方式及模拟卸载登记都写入该目录的 `RCEasyControl-Isolated` 子目录。后续操作应传入同一个 `--test-root`。
测试还会构造超过 259 个字符的事务文件路径，验证中断恢复、回滚和已安装卸载器的路径上限。测试工作目录较深时，请将 `-WorkDirectory` 指向较短的本机测试目录。

## English

The installer is a single EXE containing the WPF interface, application files, and uninstaller. It runs with current-user permissions on x64 Windows 10 version 2004 or later, or Windows 11 with .NET Framework 4.8 installed. You can open the application from the Start menu after setup.

### Build

Install Visual Studio 2022 or Build Tools 2022 with MSBuild and Roslyn, and .NET Framework 4.8. Follow the [build instructions](../docs/build.md) to build the x64 app and copy its third-party notices, then run the following command from the product source root.

```powershell
.\setup\build.ps1 -Payload .\bin `
    -OutFile .\dist\RCEasyControl-1.1.0-windows-x64-setup.exe -Version 1.1.0
```

`-Payload` points to a flat directory containing the application files. Setup embeds only the files listed below.

| File | Requirement |
| --- | --- |
| `RCEasyControl.exe` | Required |
| `RCEasyControl.Capture.dll` | Required, standard capture module |
| `RCEasyControl.Graphics.dll` | Optional, closed-source graphics plugin. Omit it for a standard package |
| `README.md` | Optional application documentation |
| `THIRD-PARTY-NOTICES.txt` | Include the third-party notices with the distributed application |
| `Connect-Codex.cmd` | Optional Codex connection script |

`-Version` defaults to `1.1.0`. `-WorkDirectory` sets the temporary build directory and defaults to the parent directory of `-OutFile`. Place `-OutFile` outside the payload directory.
If the build directory is deeply nested, pass a shorter local path to `-WorkDirectory`. To run the installer, place the EXE at a full path of 252 characters or fewer.

### Install, maintain, and uninstall

- Setup installs to `%LOCALAPPDATA%\Programs\RCEasyControl` and adds a Start menu shortcut. The desktop shortcut is off by default for a fresh install. Updates and repairs keep the existing choice by default.
- Exit the installed app and end any MCP client session using that copy before running a newer package to update it or a package of the same version to repair it. Setup rejects an older package when a newer version is installed. A package with the graphics plugin installs or restores it. A standard package removes an earlier plugin recorded in the installation manifest.
- A version update keeps one previous-version snapshot. Choose rollback in the release installer or pass `--rollback` to swap the current and previous versions while keeping your desktop shortcut choice.
- Uninstall through Windows Installed apps or `RCEasyControl-Uninstall.exe`. Setup removes managed application files, shortcuts, the uninstall entry, and the rollback snapshot. It retains settings, saved tasks and any installed enhanced voice pack under `%LOCALAPPDATA%\RCEasyControl`. If you registered this copy in Codex, stop any active share and remove its registration from **接入 Codex** before uninstalling.
- Setup checks managed files against the SHA-256 hashes in its manifest. It reports a conflict when a managed file has been replaced or a package with the plugin encounters an unrecorded file of the same name. A standard package leaves a same-name plugin alone when neither the current nor the target manifest records it.
- Transaction files and rollback snapshots can use paths longer than 259 characters. The installed uninstaller's full path can be up to 252 characters, leaving room for the .NET Framework startup lookup of the `.config` file. Required shortcut paths can be up to 259 characters. Setup reports the affected path when it exceeds either limit.

```powershell
$setup = '.\dist\RCEasyControl-1.1.0-windows-x64-setup.exe'
(Start-Process $setup -WindowStyle Hidden -ArgumentList '--install --quiet --desktop' -Wait -PassThru).ExitCode
(Start-Process $setup -WindowStyle Hidden -ArgumentList '--rollback --quiet' -Wait -PassThru).ExitCode
(Start-Process $setup -WindowStyle Hidden -ArgumentList '--uninstall --quiet' -Wait -PassThru).ExitCode
```

The release EXE defaults to `--install`, and the installed uninstaller defaults to `--uninstall`. Use `--desktop` or `--no-desktop` with install, update, or repair. Quiet exit codes are `0` for success, `1` for failure, `2` for invalid arguments, `3` for files in use or another setup operation in progress, and `4` for a path, ownership, or version conflict.

### Isolated testing

```powershell
New-Item -ItemType Directory -Force .\setup-tests | Out-Null
.\setup\test.ps1 -Payload .\bin -WorkDirectory .\setup-tests
```

The suite copies the x64 application files into test payloads. It exercises installation with and without the graphics plugin, repair, updates, rollback, uninstall, failure recovery, and file ownership checks. The suite creates a content fixture when the source payload omits the plugin. To test a single setup EXE, add `--test-root "<existing absolute local path>"` to the quiet command. Setup writes the installed files, shortcuts, and substitute uninstall entry under the `RCEasyControl-Isolated` subdirectory. Pass the same `--test-root` for subsequent operations.
The suite also exercises recovery and rollback with transaction files beyond 259 characters, and launches the installed uninstaller at the supported path limit. If the test workspace is deeply nested, use a shorter local `-WorkDirectory`.
