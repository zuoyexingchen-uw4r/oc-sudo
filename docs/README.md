# opencode-sudo（Windows）

> 仓库：<https://github.com/zuoyexingchen-uw4r/oc-sudo>  
> 一个面向 OpenCode 的 Windows 本地 MCP 工具：让 agent 经过**托盘审批**后，以管理员 / SYSTEM / TrustedInstaller 身份执行命令。

## 特性

- **三种身份**：`admin`（管理员）、`system`（SYSTEM）、`trustedinstaller`（实验性，见下文），日常优先使用 admin / system。
- **服务端审批**：是否允许执行由 `sudo-server.exe` 在系统托盘弹出窗口决定，MCP 参数、工具描述和 agent 输出都无法绕过。
- **admin 自动批准**：支持“允许并记住 / 仅本次允许 / 拒绝”；可在会话内记住，也可在令牌管理页保存为持久预设，并可选校验引用脚本/程序的内容哈希。
- **项目配对码**：每个项目一个 6 位数字配对码，空闲 15 分钟自动禁用，连续输错 5 次锁定。
- **任务管理**：运行中的任务可在托盘查看并结束整个进程树；stdout / stderr 捕获上限可配置。
- **审计与日志**：配对、审批、缓存和逐令牌执行均有记录。
- **无需安装服务**：不写开机自启、不注册服务，server 退出后下次调用重新 UAC。

通过 MCP 让 OpenCode 里的 agent 以管理员 / SYSTEM / TrustedInstaller 身份执行命令；其中 **TrustedInstaller 为实验性身份**（部分系统会拒绝打开其令牌，见下文），日常优先使用 admin / system。分为两个进程：

```
OpenCode ── stdio MCP ──> mcp-client (node, 每个 MCP 连接一个, 不提权)
                                  │  named pipe + 项目配对码
                                  ▼
                           sudo-server.exe (管理员, 托盘常驻, 首次调用时 UAC 启动)
                           ├─ 配对码 / 启用-禁用-续期
                           ├─ 审批窗口（admin 可记住，SYSTEM/TI 每次审批）
                           ├─ admin 审批缓存（本次解锁 + 本次配对内有效）
                           ├─ 任务表（Job Object，单个/全部结束）
                           └─ 审计日志
```

- mcp-client 不持有任何特权，只负责 MCP 工具、读取用户配置、连接/通过 UAC 拉起 server。
- server 是唯一提权进程，也是唯一能批准和执行命令的地方；审批窗口由 server 自己显示，不经过 OpenCode 或 MCP 参数。
- 不安装服务、不写开机自启。server 退出后下次调用重新 UAC。

## 环境要求

- Windows 10/11 x64，交互式桌面会话（需要 UAC 和托盘；纯服务/无桌面会话不支持审批窗口）。
- OpenCode V2（使用 `mcp.servers` 配置），`node` 在 PATH 中（已用 Node 24 测试）。
- `sudo-server.exe` 为 .NET Framework 4.x 程序（Windows 自带运行时）。

## 安装

1. 克隆仓库（仓库内已附带生产构建 `assets/dist/sudo-server.exe` 和自测脚本，无需自己编译）：

```sh
git clone https://github.com/zuoyexingchen-uw4r/oc-sudo.git
```

2. 保持仓库目录结构不变（`plugin/`、`assets/dist/sudo-server.exe`），或至少保证 `plugin/client.mjs` 能找到 `../assets/dist/sudo-server.exe`；也可以用环境变量 `OPENCODE_SUDO_SERVER` 指定 exe 的绝对路径。
3. 在项目或全局 `opencode.jsonc` 加入（把路径换成实际绝对路径，可参考 [`opencode.jsonc.example`](opencode.jsonc.example)）：

```jsonc
{
  "$schema": "https://opencode.ai/config.json",
  "mcp": {
    "servers": {
      "opencode-sudo": {
        "type": "local",
        "command": ["node", "D:\\path\\to\\oc-sudo\\plugin\\client.mjs"],
        "codemode": false
      }
    }
  }
}
```

`codemode: false` 让工具直接出现在工具列表里（`opencode_sudo_sudo_exec` 等），这只是使用上的选择，不是必须。不要把项目目录写进 `cwd` 为 `~` 之类的固定值——client 用进程的当前目录作为“项目”，OpenCode 默认把 MCP 的 cwd 设为当前工作区，正好合适。

4. 重启 OpenCode 或重新加载 MCP。`opencode mcp list` 应能看到 `opencode-sudo` 已连接。

`plugin/package.json` 只是元数据；本插件不是 OpenCode 的 TS 插件，不需要 `opencode plugin add`。

## 首次使用流程

1. agent 调用 `sudo_exec`，client 发现 server 未运行，用 UAC 启动它。用户在弹出的 UAC 里点“是”。（取消则工具返回失败，不会重试弹窗。）
2. 系统托盘出现盾牌图标 `sudo-server`。此时项目还没有配对码，工具返回“尚未配对……请用 ask/question 工具询问用户”。
3. 用户右键托盘图标 → **设置项目配对码...**，项目目录填当前项目路径，设一个 6 位数字（如 `482913`）。
4. agent 用 OpenCode 的 ask/question 工具问用户要配对码，用户给出后 agent 调用 `sudo_pair(code)`。client 校验成功后把码保存到 `~/.config/opencode/sudo/keys.json`（按项目路径）。
5. 之后 `sudo_exec` 可以正常调用，每次未命中的命令都会在 server 弹出审批窗口。

用户在托盘设置配对码时，项目路径一般可以直接从 agent 的提示里复制；也可以点“浏览...”。

## MCP 工具

| 工具 | 作用 |
| --- | --- |
| `sudo_exec` | `{ identity: "admin"\|"system"\|"trustedinstaller", command, cwd?, timeoutMs?, reason? }`。通过 `cmd.exe /d /s /c` 执行，返回身份、退出码、stdout、stderr、耗时、任务 ID、PID。默认超时 120s，最大 600s，超时或 client 断开默认结束整个进程树。`trustedinstaller` 为实验性，失败时返回 `token_unavailable` 并提示改用 system/admin。 |
| `sudo_pair` | `{ code }`。提交用户提供的 6 位配对码；成功后写入 `keys.json`。错误码不会保存。 |
| `sudo_status` | 查看 server 是否运行、项目是否已保存 key、server 是否管理员、本项目运行中的任务。不会启动 server。 |

工具返回 `isError: true` 时都附带说明：缺配对码 → 让 agent 问用户；配对码被禁用 → 让用户查看托盘中的尝试连接窗口；UAC 取消 → 让用户重新发起。**配对码只能来自用户，agent 不应猜测或编造。**

## 配对码生命周期

每个项目一个 6 位数字配对码，保存在 `~/.config/opencode/sudo/server.json`；client 侧保存在 `~/.config/opencode/sudo/keys.json`。两者都在用户配置目录，不写进项目仓库（用户可自行决定是否另存）。

```
启用 ──最后一次工具调用超过 15 分钟──> 禁用（保留 key，不杀运行中任务）
禁用 ──用户点「解除禁用并续期」──> 询问是否保留 admin 缓存 ──> 启用
禁用 ──用户点「销毁配对码」──> 删除
启用 ──用户点「禁用」──> 禁用
```

- 空闲判断按该项目的最后一次调用（`hello`）时间；服务端每 3 秒检查一次，下一次连接时也会检查。
- 被禁用的配对码再来连接时，server 在托盘弹出“配对码 xxx 已因空闲被禁用，正在尝试连接”，显示 client 的 PID/镜像/cwd、时间，并提供：
  - **解除禁用并续期…**：进入续期窗口，列出该配对码记住的 admin 命令，让用户选择“续期并保留缓存”或“续期并清空缓存”；
  - **销毁配对码**：二次确认后删除，并清空它的 admin 缓存；
  - **忽略**：什么都不做。同一个项目 20 秒内不重复弹窗。
- 连续输错 5 次会锁定该配对码，正确输入也会被拒，直到用户在状态窗口点击“解除失败锁定”。

client 断开不会删除磁盘上的 key，key 可以长期存在、跨天复用。

## 审批与 admin 缓存

- **admin**：使用 server 自身的管理员令牌执行（server 以管理员身份运行）。未命中缓存时审批窗口提供“允许并记住 / 仅本次允许 / 拒绝”；选“允许并记住”后，缓存挂在“项目 + 当前配对码 + 本次 server 解锁”下。缓存只存在 server 内存里，server 退出、锁定、重启或 UAC 重新拉起后全部清空；配对码被销毁/更改时也会清空。
- 记住模式可选是否校验内容哈希（审批窗口下方复选框“记住时校验引用文件/程序的内容哈希”）。**哈希只对“单条命令且引用了现有可校验的脚本/程序文件”有意义**：
  - **哈希模式（可用时默认勾选）**：缓存键 = `identity + cwd + 完整命令文本 + cmd.exe 哈希 + 命令中引用的程序/脚本文件（.exe/.bat/.cmd/.ps1/.py/.js/.vbs 等）的路径与内容哈希`。引用的脚本/程序内容一变，缓存失效并重新询问。
  - **仅命令文本模式**：缓存键 = `identity + cwd + 完整命令文本`，忽略引用文件内容。适合程序调试场景：同一个 exe/脚本路径不变、每次重新编译后内容哈希都变，仍然自动批准。
  - **内联命令、多命令拼接（含 `&`、`|`、`>`、`<`、`;` 或换行）、没有引用现有脚本/程序文件的命令**：复选框自动禁用并显示“仅按命令文本匹配（无哈希可校验）”，直接按命令文本记住，不会再出现“内联 PowerShell 还要校验哈希”的情况。命令引用了不存在/不可读的文件时同样只能按文本记住。
  - 两种模式的条目都会显示在“自动批准条目”中（“匹配方式”列为“命令+文件哈希”或“仅命令文本”；旧版遗留的内联哈希条目也按“仅命令文本”显示）。
- **system / trustedinstaller**：不询问是否记住，每次调用都弹审批，只有“允许执行 / 拒绝”，默认动作是拒绝（关闭窗口或 Esc 即拒绝）。SYSTEM 令牌从 `lsass.exe`/`winlogon.exe` 等进程复制并校验 `S-1-5-18`；TrustedInstaller 令牌来自 `TrustedInstaller` 服务（读取 `SERVICE_STATUS_PROCESS.dwProcessId`，偏移 28；未运行会尝试启动并轮询最多 15 秒），复制为 Primary Token 后用 `CreateProcessWithTokenW` 创建命令进程。令牌在 server 进程内缓存复用；**获取失败不会永久缓存**，下次调用会重试，托盘状态行显示具体失败步骤（OpenSCManager / OpenService / 服务状态 / OpenProcess / OpenProcessToken / DuplicateTokenEx 的错误码）。`CreateProcessWithTokenW` 失败时不会回退到低权限执行，会返回错误。
  - **TrustedInstaller 是实验性身份**：即使 server 是管理员、`SeDebugPrivilege` 已启用且能打开 TrustedInstaller 进程句柄（`PROCESS_QUERY_INFORMATION` 甚至 `0x1F0FFF` 都成功），某些 Windows 版本/安全软件仍会让 `OpenProcessToken` 固定返回 `ERROR_ACCESS_DENIED(5)`。此时 server 会自动尝试**父进程继承回退**：以 TrustedInstaller 服务进程句柄（需要 `PROCESS_CREATE_PROCESS`，打不开则退回 `PROCESS_ALL_ACCESS`）作为 `PROC_THREAD_ATTRIBUTE_PARENT_PROCESS`，调用 `CreateProcessW`（`EXTENDED_STARTUPINFO_PRESENT`）创建子进程；不显式指定令牌时子进程继承父进程的 TI 令牌，因此完全不需要 `OpenProcessToken`。这是 James Forshaw *The Art of Becoming TrustedInstaller*（NtObjectManager `New-Win32Process -ParentProcess`）使用的同一机制，本插件用原生 API 实现，不依赖 PowerShell 模块。由于指定父进程后子进程继承的是 **TI 进程**的句柄表，server 会先用 `DuplicateHandle` 把 stdin/stdout/stderr 管道句柄以可继承方式复制进 TI 进程（需要 `PROCESS_DUP_HANDLE`），把复制后的远端句柄值填入 `STARTUPINFO`，创建子进程/失败后再关闭 TI 进程里的临时句柄；否则命令能执行但 stdout/stderr 捕获为空。回退成功后在状态行/令牌管理页显示“已用父进程继承方式执行”。若两种方式都失败才返回 `token_unavailable` 并附两边的诊断，agent 应改用 `system` 或 `admin`。代码会同时尝试 `PROCESS_QUERY_INFORMATION` 和 `PROCESS_QUERY_LIMITED_INFORMATION` 并在诊断里分别列出结果。
- 命令统一用 `cmd.exe /d /s /c "<command>"` 执行，因此命令是单条字符串、无 TTY、不建议交互式程序（如 `notepad`、需要密码输入的命令）。
- **输出上限可配置**：`server.json` 的 `settings.maxOutputKB`（16–16384 KB，默认 256 KB）限制 stdout 和 stderr **各自**的捕获量，超过后截断并标记 `truncated` 与“输出超过上限，已截断”。状态窗口工具栏的 **输出上限...** 可即时修改并保存。client 不再做 60k 字符二次截断，完整转发 server 返回的内容。

## 托盘与任务管理

双击托盘盾牌或右键 → **状态 / 任务...**：

状态窗口分为四个区域：顶部状态、项目配对码（表格 + 工具栏）、运行中的任务、底部任务操作栏。

- 项目列表：项目路径、配对码、状态（启用/已禁用/已锁定）、上次调用、**自动批准条目**（该项目当前记住的 admin 命令数）、失败次数（连续输错配对码的次数）、**TTL倒计时**（距空闲自动禁用的剩余时间 `mm:ss`，禁用后显示“已禁用”，每秒刷新）、**client存活**（`在线 PID …` / `离线 (上次 PID …)` / `无连接`，按配对时记录的 client 进程 PID 是否仍存活及其启动时间判断）。
- 项目工具栏按钮（按从左到右顺序）：
  - **修改配对码**：打开设置窗口，可改项目路径/配对码；更换配对码会清空该项目的自动批准条目。
  - **续期**：仅启用中的项目可用，打开续期窗口并列出自动批准条目，选择保留或清空。
  - **禁用**：立即禁用所选项目的配对码（不杀运行中任务）。
  - **恢复**：仅禁用中的项目可用，直接续期 15 分钟并保留已有自动批准条目。
  - **删除**：二次确认后删除配对码及其自动批准条目。
  - **查看规则**：打开“令牌管理与自动批准规则”页面查看/清除自动批准条目。
  - **清除失败锁**：仅当配对码因连续输错 5 次被锁定时可用。**什么是失败锁**：每个项目连续输错 5 次配对码后，server 会锁定该配对码，之后即使输入正确也会被拒绝（防在线爆破）；该按钮就是把锁定状态和错误计数清零（不会改变配对码或清空自动批准条目）。
  - **令牌管理**：打开“令牌管理与自动批准规则”页面查看令牌状态和规则。
  - **输出上限...**：修改 stdout/stderr 各自的最大捕获 KB 数并立即生效。
- 运行中的任务：由 server 启动且仍在运行的任务（ID、身份、PID、项目、开始时间、命令）。底部 **结束所选** / **结束全部** 内部用 `TerminateJobObject` 结束整棵进程树（比 `taskkill /f /t` 更可靠）；若 Job 分配失败（例如 TI 子进程继承了 TI 服务自身的 Job）则回退到 `TerminateProcess`。
- 勾选“client 断开时保留任务继续运行”：默认关闭（client 断开即杀任务）；勾选后任务继续运行并仍可在托盘结束。保存在 `server.json` 的 `settings.keepRunningOnDisconnect`。
- 右键菜单“锁定并退出（清空 admin 缓存）”：清空管理员审批缓存并退出 server，下次调用重新 UAC。
- 顶部状态区两行显示：
  - `当前状态：admin 已解锁/未解锁    system 可获取/不可获取/待检测    trustedinstaller 可获取/不可获取/待检测    SeDebug 已启用/未启用`
  - `运行中任务：N    已连接的客户端：N    （空闲自动禁用 15 分钟）`
  - “待检测”表示尚未尝试获取该令牌；点一次“自测...”或首次使用该身份后变为“可获取/不可获取”。TI 在令牌复制不可用但父进程继承回退成功时显示“可获取”。“已连接的客户端”按当前仍存活的已配对 client 进程 PID 去重计数。
- 项目工具栏末尾还有 **自测...** 按钮（托盘菜单也有“自测（whoami / 输出 / 输入）...”）。

### 令牌管理页面

托盘右键 → **令牌管理与自动批准规则...**（或状态窗口里的“查看规则”/“令牌管理”按钮）打开独立页面：

- 顶部列出三类令牌状态：`admin`（server 自身管理员令牌）、`system`（SYSTEM 令牌）、`trustedinstaller`（TrustedInstaller 令牌，实验性）——是否已获取，失败时显示完整诊断。
- **自动批准条目**分组：表格列出本次 server 解锁期间记住的 admin 命令（令牌、项目、匹配方式、记住时间、工作目录、命令）。随续期“保留/清空”、删除配对码、修改配对码、锁定退出而清空。按钮：**清空所选**、**清空全部**（二次确认）、**移到用户预设...**——把选中的会话条目转为持久预设，并在弹窗中预填项目/工作目录/命令/匹配方式，可修改规则内容和触发条件后保存；保存成功后原会话条目被移除。
- **预设自动批准命令**分组：表格列出用户提前预设的 admin 命令（项目、工作目录、匹配方式、命令、创建时间），持久保存在 `server.json` 的 `presets` 中。按钮：**添加预设...**（填写项目目录、工作目录可留空默认项目目录、命令，并可勾选/取消“匹配引用文件/程序的内容哈希”）、**删除所选预设**。
  - 预设只对 `admin` 生效；`system` / `trustedinstaller` 始终逐次审批。
  - **勾选哈希（matchHash=true，默认）**：匹配条件为项目 + 工作目录 + 完整命令文本 + 引用文件哈希；仅当命令是单条且引用了现有可校验的脚本/程序文件时可用。内联/多命令拼接或引用文件不存在时保存会报错，提示取消勾选改用仅命令文本。脚本或程序内容变化后哈希不匹配，预设自动失效并重新弹审批。
  - **取消勾选（matchHash=false，仅命令文本）**：只匹配项目 + 工作目录 + 完整命令文本，不校验文件内容，也不要求文件已存在；适合反复编译/调试同一路径的 exe 或脚本，以及内联/拼接命令。表格“匹配方式”列显示“命令+文件哈希”或“仅命令文本”。
  - 已经存在同项目/同目录/同命令的预设时再次添加，只会把匹配方式更新为这次的选择。**编辑所选...**可修改预设的项目、工作目录、命令和匹配方式。
  - 项目表格里的“自动批准条目”数量 = 当前会话记住的条目数 + 该项目的预设数。删除配对码会一并删除该项目的预设。
- 底部：刷新、关闭。

### 自测

托盘右键 → **自测（whoami / 输出 / 输入）...**（或状态窗口的“自测...”按钮）会打开自测窗口，依次以 `admin`、`system`、`trustedinstaller` 身份运行 `sudo-server.exe` 同目录下的三个脚本：

- `selftest-admin.cmd`
- `selftest-system.cmd`
- `selftest-trustedinstaller.cmd`

脚本源码在 `assets/selftest/`，构建时复制到 exe 所在目录（服务器根目录）。默认脚本内容：

```bat
@echo off
setlocal EnableExtensions
echo SELFTEST_BEGIN
echo whoami:
%SystemRoot%\System32\whoami.exe
echo user sid:
%SystemRoot%\System32\whoami.exe /user
echo groups:
%SystemRoot%\System32\whoami.exe /groups | %SystemRoot%\System32\findstr.exe /i /c:"S-1-5-18" /c:"S-1-5-32-544" /c:"S-1-5-80-956008885"
set "TESTLINE="
set /p TESTLINE=
echo INPUT=%TESTLINE%
echo SELFTEST_END
exit /b 0
```

（脚本内用 `%SystemRoot%\System32\...` 全路径，避免 PATH 里 MSYS/Git Bash 的 `whoami` 抢先被调用。）

自测由用户从托盘触发，不经过审批；server 通过 stdin 管道写入测试行 `selftest-input-ok`，捕获 stdout/stderr，并对每个身份判定：

- 退出码 0、未超时；
- stdout 同时包含 `SELFTEST_BEGIN` 和 `SELFTEST_END`（证明管道输出捕获正常）；
- 包含 `INPUT=selftest-input-ok`（证明 stdin 输入正常）；
- `whoami` 输出与预期 SID：admin 含 `S-1-5-32-544`（Administrators 组），system 含 `S-1-5-18`（LocalSystem 用户 SID，由 `whoami /user` 输出；`whoami /groups` 不会列出用户自身 SID），trustedinstaller 含 `S-1-5-80-956008885`（TrustedInstaller 服务组 SID）；
- 窗口按身份输出 `[PASS]/[FAIL]`、耗时、各项检查与 stdout/stderr；同时写审计和对应的 `logs/<身份>.log`。

自测结果也会更新引擎的令牌状态，使状态栏从“待检测”变为“可获取/不可获取”。

### 逐令牌执行日志

每次经审批后调用执行（包括因令牌不可用而失败的调用）都会追加到 `logs/<令牌>.log`：`admin.log`、`system.log`、`trustedinstaller.log`，每行一条 JSON：

```json
{"ts":"...","token":"admin","project":"D:\\work\\foo","command":"whoami /groups","cwd":"D:\\work\\foo","ok":true,"error":null,"exitCode":0,"durationMs":120,"outputPreview":"USER INFORMATION ..."}
```

- `token` 为身份令牌（admin / system / trustedinstaller），`command` 为执行内容。
- `outputPreview` 为返回内容（stdout，若空则 stderr，再空则错误消息）去掉首尾空白后的**最多 100 个字符**；超出部分不记录。
- 拒绝的审批请求不会写这里（审计日志 `audit.jsonl` 会记录拒绝决定）。

任务完成或超时后自动从列表移除。

## 文件与日志

```
%USERPROFILE%\.config\opencode\sudo\
  server.json   server 自己的项目列表、配对码、状态、设置
  keys.json     mcp-client 保存的项目配对码（由 sudo_pair 写入）
  audit.jsonl   审计日志：配对成功/失败/禁用尝试、审批决定、缓存增删、任务开始/结束、结束任务、server 启动/停止等
  logs\
    admin.log             admin 令牌执行日志（token + 命令 + 最多 100 字符返回内容）
    system.log            SYSTEM 令牌执行日志
    trustedinstaller.log  TrustedInstaller 令牌执行日志（实验性）
```

可用环境变量 `OPENCODE_SUDO_HOME` 指向别的配置目录（自动化测试用；通过 UAC 启动的 server 会继承 client 的环境）。审计日志里会记录命令原文，方便追溯，也可能包含敏感信息，注意保护该目录。

## 构建与测试

在仓库根目录执行：

```powershell
# 生产构建 -> assets/dist/sudo-server.exe
powershell -ExecutionPolicy Bypass -File assets\build.ps1

# 测试构建（带 SUDO_TEST，仅用于自动化测试）-> etc/dist/sudo-server-test.exe
powershell -ExecutionPolicy Bypass -File assets\build-test.ps1

# 集成测试：非提权测试 server + 真实 mcp-client stdio
node etc\integration-test.mjs
```

需要 .NET Framework 4.x 自带的 `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`（Windows 10/11 默认已安装）和 Node.js。测试构建产物（`etc/dist/`）、`*.old.exe` / `*.build.exe`、日志和本地配置都已在 `.gitignore` 中忽略，不会提交到仓库。

`build.ps1` 先编译到临时文件名再替换 `dist\sudo-server.exe`。如果旧 server 正在运行、无法覆盖，会把旧文件改名为 `sudo-server.old.exe` 再放入新构建；旧进程仍继续使用改名后的镜像，需要从托盘退出旧 server，下一次调用才会 UAC 启动新版本。

集成测试（29 项，覆盖可配置输出上限 64 KB 与 client 不二次截断）：MCP 初始化/工具列表、无 key 提示、错误 key 不保存、`sudo_pair` 保存、admin 执行、同命令命中缓存（审计里第二次为 `cache_hit`）、哈希预设命令自动批准（审计 `preset_hit`）、仅命令文本预设（`matchHash: false`）在脚本内容修改后仍自动批准、不同命令重新审批、SYSTEM 不走缓存（非提权测试 server 返回 `token_unavailable`）、逐令牌日志文件与 100 字符输出上限、状态查询、运行中任务可见与被结束、禁用 key 拒绝并保存、连续 5 次错误锁定。测试只启动测试构建并用 `OPENCODE_SUDO_ALLOW_UNELEVATED=1` / `OPENCODE_SUDO_TEST_AUTOAPPROVE=remember`，**这两个变量在生产构建中不生效**。

测试与生产环境隔离：设置 `OPENCODE_SUDO_HOME` 时，管道名和单实例互斥体名都会额外混入该配置目录（不设置时保持默认命名）。因此集成测试可以在生产 server 运行期间执行，不会再连到生产 server 上；测试结束后也不会干扰生产 server。若修改了 `assets/dist/sudo-server.exe`，已在运行的旧 server 仍是旧代码，需要从托盘“锁定并退出”后让 client 重新通过 UAC 启动新版本。

真实提权路径（UAC、管理员执行、SYSTEM/TI 令牌）需要在交互桌面上手动验证：

1. 按“安装”配置好 MCP，在 OpenCode 里让 agent 调用 `sudo_exec`（或先用测试路径）触发 UAC，点“是”。
2. 托盘设置项目配对码，`sudo_pair` 配对。
3. agent 执行 `sudo_exec identity=admin command="whoami /groups | findstr /i administrator"`，在审批窗口点“允许并记住”；重复同一命令应不再弹窗（看 `audit.jsonl` 的 `cache_hit`）。
4. `identity=system command="whoami"` 应弹审批，批准后返回 `nt authority\system`，每次都弹审批。
5. `identity=trustedinstaller command="whoami"` 为实验性：会弹审批并返回 `nt service\trustedinstaller`。能复制令牌时走 `CreateProcessWithTokenW`；系统拒绝 `OpenProcessToken`（常见为 `err=5`）时自动改用父进程继承回退（`PROC_THREAD_ATTRIBUTE_PARENT_PROCESS` + 把管道句柄 `DuplicateHandle` 到 TI 进程以继承 stdout/stderr）。两种方式都失败才返回 `token_unavailable` 并在托盘/令牌管理页给出诊断。

## 安全边界与已知限制

- **这是本机特权工具，不是沙箱。** SYSTEM/TrustedInstaller 等同最高本地权限。审批窗口由管理员 server 自己显示，OpenCode 的权限提示、工具参数、agent 输出都不能代替服务器侧审批；但已获准的 admin 代码具备管理员权限，理论上能结束/篡改同级进程。项目没有做（v1 明确不做）：DLL 注入约束、SYSTEM 服务、Ctrl+Alt+Del 急停、持久配对、sys 提权常驻。
- 配对码是“项目能力标识”而非强认证：同用户进程（包括 agent 通过普通 shell 启动的进程）可以读取 `keys.json`/`server.json` 并连接命名管道；命名管道 ACL 只挡住其它用户和低完整性进程。真正的闸门是 server 侧审批与 admin 缓存规则。
- `system`/`ti` 通过复制系统进程令牌实现，行为和 MinSudo/NSudo 类似，可能被杀软/EDR 告警或拦截；这是预期风险。
- OpenCode 按项目目录复用本地 MCP 连接，多个对话可能共用一个 client；client 生命周期不由对话保证。因此配对与缓存绑定在“client 连接 + 项目配对码”上，并用 15 分钟空闲禁用兜底。
- 无桌面/无交互会话（服务、CI、部分远程环境）无法显示 UAC 和审批窗口，工具会失败或无法批准。
- 只支持 Windows x64；cmd.exe 路径固定为系统目录；命令无 stdin 输入、无 TTY。

## 目录结构

```
oc-sudo/                   仓库根目录
  .gitignore               忽略测试产物、旧构建、日志和本地配置
  plugin/
    client.mjs             MCP stdio server + 管道客户端 + keys.json 管理
    package.json
  assets/
    server/                C# 源码（Native/Exec/Server/UI/Program + app.manifest）
    selftest/              自测脚本源码（构建时复制到 dist/ 服务器根目录）
    dist/sudo-server.exe   生产构建产物（同目录含 selftest-*.cmd）
    build.ps1 / build-test.ps1
  docs/
    README.md / opencode.jsonc.example
  etc/
    integration-test.mjs   自动化集成测试
    dist/                  仅测试用构建产物（不入库）
```

被忽略的产物示例：`assets/dist/sudo-server.old.exe`、`assets/dist/*.build.exe`、`etc/dist/`、`logs/`、`*.log`、`keys.json`、`server.json`、`node_modules/`。用户配置默认存放在 `%USERPROFILE%\.config\opencode\sudo\`，不在仓库目录内。
