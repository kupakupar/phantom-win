# Tier 4 Windows Child Sessions 独立可行性验证报告

- **工作区**：`<repo-root>`（分支 `swarm/tier4-spike`，基于 `b566117`）
- **验证工程**：[Tier4ChildSessionProbe.csproj](./Tier4ChildSessionProbe.csproj)、[Tier4ChildSessionProbe.Tests.csproj](./tests/Tier4ChildSessionProbe.Tests.csproj)（独立于 `PhantomWin.sln`）
- **采集时间 (UTC)**：`2026-11-26T15:58:02.2126912+00:00`
- **环境锁状态**：严格遵守 Wave 1 桌面零污染锁，全程仅执行**只读探测与合规核查**，未调用 `WTSEnableChildSessions(TRUE)`，未启动 `TermService`，未建立真实 RDP 回环子会话连接，未创建任何前台/可见窗口，未修改任何系统注册表或服务状态。
- **依据文档**：[phantomwin-final-plan.md §3.8](../../docs/phantomwin-final-plan.md#L331-L342)

---

## 终审裁决：**不做（关闭 Tier 4 子会话议题）**

依据 `docs/phantomwin-final-plan.md` §3.8 裁决铁律：

> 「六项全过记为做，任一不过或权限/许可受阻则客观记为不做并关闭议题。」

在 Wave 1 阶段已从本机实测状态、Windows 会话内核架构、RDP 协议渲染机制与 Windows 11 Pro 许可条款四方面取得充分确定性证据：

- **第 1 项（Blocked）**：本机 `WTSIsChildSessionsEnabled = False`，`TermService` 未运行且 `fDenyTSConnections = 1`；常规非提权 Medium-IL 宿主对 `Terminal Server` 注册表键无写权限（`SecurityException`）且无权启动 `TermService`（`ERROR_ACCESS_DENIED = 5`），启用必须依赖本地管理员 UAC 提权。
- **第 2 项（Blocked）**：受前置开关未启及本机无密码账号特征（`MicrosoftAccount` + `PasswordRequired=False` + `CloudAP` + `DevicePasswordLessBuildVersion=2` + Windows Hello PIN + `LimitBlankPasswordUse=1` + `UserAuthentication=1`）双重门槛阻断；微软官方明确记录 PIN 登录在 Child Session 中仅首次有效且无密码/策略限制易触发凭据弹窗。
- **第 3 项（Fail）**：本机未配置 `RemoteDesktop_SuppressWhenMinimized`，默认最小化即抑制 GUI 渲染；且 **RDP 断连（Disconnect）后子会话明确停止图形渲染**（`RemoteDesktop_SuppressWhenMinimized` 对断连无效），不满足“最小化或断连后持续渲染并接受输入”。
- **第 4 项（Conditional）**：即便绕过权限开启，全局系统任意时刻仅允许 **1 个**并发子会话，且必须依赖父会话 ActiveX 容器维持（若隐藏/最小化又触发第 3 项渲染停滞，且剪贴板默认父子共享）。
- **第 5 项（Fail）**：Windows 进程 `SessionId` 与 `WinSta0\Default` 在创建时固化，**目标应用必须在子会话内重新启动独立实例**，无法操作用户父会话中已打开的窗口，且 Office 等单实例应用无法同时在父子会话中双开。
- **第 6 项（Conditional）**：仅在严格限定同一物理用户本地交互、不绕过 `termsrv.dll` 且最多 1 个辅助子会话时原则上兼容单机条款；任何多用户并发、多代理/远程复用、无人值守服务化或系统二进制补丁均明确违反 Windows 11 Pro 许可条款及微软 `Product Terms`。

因多项关键前提已客观受阻或明确不成立（第 1、3、5 项直接受阻/不满足，第 2、4、6 项存在严格前置门槛与限制），**建议正式裁决「不做」并关闭 Tier 4 议题**，无需在 Wave 2 投入成本做实机回环补测（除非总控未来仅出于学术/备忘目的另行批准提权并解除桌面锁后重跑）。

---

## 本机环境基线与可复现只读验证

### 1. 本机系统与 RDP 组件实测基线

| 观测维度 | 实测结果（`26100.8246`） |
| :--- | :--- |
| 操作系统版本 | `Windows 10 Pro`（注册表兼容值） / `EditionID=Professional` / `DisplayVersion=24H2` / `Build=26100.8246`（`BuildLabEx=26100.1.amd64fre.ge_release.240331-1435`） |
| 许可激活通道 | `Windows(R), Professional edition`，`VOLUME_MAK channel`，`LicenseStatus=1` |
| 子会话 API 状态 | `WTSIsChildSessionsEnabled`: `callOk=True, enabled=False, lastErr=0`<br>`WTSGetChildSessionId`: `callOk=False, sessionId=null (0xFFFFFFFF), lastErr=1168 (ERROR_NOT_FOUND)` |
| 当前 WTS 会话 | `Session 0` (`Services`, `WTSDisconnected`)；`Session 1` (`Console`, `WTSActive`, `WORKSTATION\user`)；`WTSGetActiveConsoleSessionId=1` |
| `Terminal Server` 注册表 | `ChildSessionsEnabled=<不存在>`；`fDenyTSConnections=1`；`fSingleSessionPerUser=1`；`AllowRemoteRPC=0` |
| `RDP-Tcp` 配置 | `SecurityLayer=2` (TLS)；`UserAuthentication=1` (NLA / CredSSP)；`PortNumber=3389` |
| 客户端最小化抑制配置 | `HKCU\Software\Microsoft\Terminal Server Client\RemoteDesktop_SuppressWhenMinimized=<不存在>`<br>`HKLM\SOFTWARE\Microsoft\Terminal Server Client\RemoteDesktop_SuppressWhenMinimized=<不存在>` |
| 核心二进制与 COM | `wtsapi32.dll` (`10.0.26100.8115`)、`mstscax.dll` (`10.0.26100.8457`)、`termsrv.dll` (`10.0.26100.9949`) 均存在；`CLSID {7CACBD7B-0D99-468F-AC33-22E495C0AFE5}` 与 `IMsRdpClient`~`IMsRdpClient10` 已注册 |
| RDP 相关服务 | `TermService` (`Stopped`, `Manual`)、`UmRdpService` (`Stopped`, `Manual`)、`SessionEnv` (`Stopped`, `Manual`) |
| 远程桌面防火墙入站规则 | `RemoteDesktop-UserMode-In-TCP` / `UDP`、`RemoteDesktop-Shadow-In-TCP`、`RemoteDesktop-In-TCP-WSS` 均 `Enabled=False` |

### 2. 可复现只读探测命令与验收输出

在 `<repo-root>` 下执行（所有 `.csproj` 已启用 `TreatWarningsAsErrors=true`、`Nullable=enable`、`BannedApiAnalyzers`）：

```powershell
Set-Location '<repo-root>'
$env:DOTNET_ROOT = "$env:LOCALAPPDATA\Microsoft\dotnet"
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"

dotnet build spikes/tier4-child-session/tests/Tier4ChildSessionProbe.Tests.csproj -c Release -warnaserror
dotnet test spikes/tier4-child-session/tests/Tier4ChildSessionProbe.Tests.csproj -c Release --no-build
dotnet run --project spikes/tier4-child-session/Tier4ChildSessionProbe.csproj -c Release --no-build -- --out spikes/tier4-child-session/probe-output.json
```

实测运行结果：
- **构建结果**：`0 个警告 / 0 个错误`
- **单元测试**：`已通过! - 失败: 0，通过: 4，已跳过: 0，总计: 4`（覆盖本机只读基线采集、现状裁决、6 项全过 vs 任一受阻规则矩阵、工程隔离与零禁用 API 静态断言）
- **结构化快照**：已生成 [probe-output.json](./probe-output.json)

---

## §3.8 六项问题逐项核查结论

### 问题 1：本机 26100.x 上 `WTSEnableChildSessions` / `WTSIsChildSessionsEnabled` 状态及当前权限能否启用

- **判定**：**Blocked（未启用，且当前标准宿主权限无法启用）**
- **实测证据**：
  1. 本机 `WTSIsChildSessionsEnabled` 返回 `True` 且 `*pbEnabled = False`（`LastError = 0`）；`WTSGetChildSessionId` 返回 `False`（`LastError = 1168 / ERROR_NOT_FOUND`）；`HKLM\SYSTEM\CurrentControlSet\Control\Terminal Server` 下无 `ChildSessionsEnabled` 值。
  2. 当前执行上下文令牌为 `WORKSTATION\user`，`TokenElevationType = TokenElevationTypeLimited`，`IsElevated = False`，`IntegrityLevel = Medium`，`BUILTIN\Administrators` 处于 `SE_GROUP_USE_FOR_DENY_ONLY`（UAC 拆分令牌受限态）。
  3. 对 `HKLM\SYSTEM\CurrentControlSet\Control\Terminal Server` 执行只读可写性探测（`Registry.LocalMachine.OpenSubKey(..., writable: true)`）直接抛出 `SecurityException: Requested registry access is not allowed.`（ACL 仅对 `Authenticated Users`/`Users` 授予 `ReadKey`，仅 `SYSTEM` 与高完整性 `Administrators` 拥有 `FullControl`）。
  4. 对 `TermService`、`UmRdpService`、`SessionEnv` 调用 `OpenService(..., SERVICE_START)` 均失败，返回 `Win32Error = 5 (ERROR_ACCESS_DENIED)`；`sc.exe sdshow TermService` 输出 SDDL 为 `D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)`，交互用户（`IU`）不具备 `RP`（`SERVICE_START`）权限。
  5. 微软官方 `Child Sessions` 与 Power Automate Picture-in-Picture 文档均明确启用子会话需要**本地管理员权限**；而 PhantomWin 自身安全基线严禁自提权或绕过 UIPI（高完整性操作直接拒绝 `ERR_UIPI_ELEVATED`）。
- **结论**：本机当前处于禁用状态，且 MCP 宿主/工作进程在常规 Medium-IL 权限下**无法启用** `WTSEnableChildSessions` 或启动 `TermService`。

### 问题 2：当前本机账号凭据（无密码/PIN/Windows Hello/密码场景）能否实际建立回环子会话

- **判定**：**Blocked（前置服务/权限未开启；且当前无密码 + CloudAP + PIN 凭据体系存在明确认证门槛；Wave 1 未触发实机回环连接）**
- **实测与凭据证据**：
  1. `Get-LocalUser WORKSTATION` 与 `NetUserGetInfo` 实测：`PrincipalSource = MicrosoftAccount`（`user@example.com`），`PasswordRequired = False`（`LocalUserFlags = 66081`，含 `UF_PASSWD_NOTREQD`）。
  2. `LsaGetLogonSessionData` / `Win32_LogonSession`（`LogonType = 2`）实测：当前交互会话认证包为 `CloudAP`；`HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\PasswordLess\Device\DevicePasswordLessBuildVersion = 2`（无密码模式）；NGC / Windows Hello PIN 凭据提供程序 `{D6886603-9D2F-4EB2-B667-1971041FA96B}` 下存在当前用户 SID 项（`LogonCredsAvailable`）；`dsregcmd /status` 显示非 Entra ID 加入（`AzureAdJoined=NO`, `NgcSet=NO`, `WamDefaultSet=YES`）。
  3. `HKLM\SYSTEM\CurrentControlSet\Control\Lsa\LimitBlankPasswordUse = 1`（禁止空密码非控制台登录）；`RDP-Tcp` 下 `SecurityLayer = 2`、`UserAuthentication = 1`（强制 NLA / CredSSP）；同时 `fDenyTSConnections = 1`、`TermService = Stopped`。
- **微软官方机制核查**：
  - 微软 Learn《Child Sessions》说明：`ConnectToChildSession=True` 在常规口令父会话且系统已提前启用子会话时可免弹窗自动登录，但**智能卡、或系统未提前启用前已登录、或非传统可委托凭据场景为例外**。
  - 微软 Learn《Run a desktop flow in picture-in-picture》（底层即 Child Sessions）明确指出：**使用 Windows PIN 登录时，PIN 认证仅在首次开启子会话时有效**；特定凭据委托策略（`Allow delegating default credentials`）或无传统口令环境会弹出凭据框要求输入传统用户名+密码，且依赖用户拥有本地用户权限分配中的 `Allow log on locally` 与 `Access this computer from the network`。
- **结论**：当前无提权环境直接受阻于开关与服务闭锁；即便由管理员开启系统开关，本机 `MicrosoftAccount` + `PasswordRequired=False` + `CloudAP` + Windows Hello PIN 组合亦无法保证稳定免交互静默建连，存在明显的密码回退/凭据弹窗门槛。

### 问题 3：RDP 客户端最小化或断连后，子会话内窗口是否继续渲染并接受输入

- **判定**：**Fail（不通过）**
- **实测与协议/官方文档依据**：
  1. 本机注册表实测：`HKCU\Software\Microsoft\Terminal Server Client` 与 `HKLM\SOFTWARE\Microsoft\Terminal Server Client` 均**不存在** `RemoteDesktop_SuppressWhenMinimized`。
  2. **最小化场景**：Windows RDP 客户端（`mstsc.exe` / `mstscax.dll`）在宿主窗口最小化时默认向会话发送渲染抑制信号，远程会话桌面进入挂起/无 GUI（GUI-less）状态，DWM 合成停滞、截屏黑屏、依赖可视化渲染或输入响应的流程失败。即便人工写入 `RemoteDesktop_SuppressWhenMinimized = 2`（需改全局客户端注册表），也仅在“保持连接且仅最小化”时生效。
  3. **断连场景**：微软官方及 RDP 技术规范明确指出 **`RemoteDesktop_SuppressWhenMinimized` 对断开连接（Disconnect）完全无效**。一旦 RDP 客户端断开连接或关闭宿主 ActiveX 容器，子会话失去显示输出终端（Display Sink），图形渲染（WGC/DXGI/DWM 帧输出）即刻停止；且按 Child Sessions 生命周期机制，断开或关闭父容器后子会话无法维持活跃前景呈现。
- **结论**：无法满足 PhantomWin“隐藏/断连后仍在后台持续渲染并接受 GUI 输入”的要求。

### 问题 4：父子会话能否共存且互不抢占父会话前台焦点

- **判定**：**Conditional（理论上仅限单子会话、在父容器维持连接时隔离，Wave 1 未实测，且存在容器与剪贴板冲突）**
- **架构分析依据**：
  1. **会话内焦点隔离**：子会话拥有独立的 `SessionId` 与 `\Sessions\<Id>\Windows\WindowStations\WinSta0\Default`，子会话内窗口焦点切换不会触发父会话（`Session 1`）的 `EVENT_SYSTEM_FOREGROUND`。
  2. **并发容量硬上限**：微软 Child Sessions 规范硬性规定——**全系统同一时刻最多只能存在 1 个活跃连接的子会话**，无法为多个并发代理或多种目标隔离提供多会话扩展。
  3. **ActiveX 宿主与剪贴板悖论**：子会话只能由父会话内的 `mstscax.dll` ActiveX 宿主窗口维持。该容器在父会话本身就是一个顶层/子窗口；若隐藏或最小化它会触发问题 3 的渲染冻结，若保持可见又侵入用户父会话桌面视野。此外，Power Automate PiP 官方文档明确记载：**剪贴板默认在父会话与子会话之间共享**（本机 `RDP-Tcp\fDisableClip = 0`），违背 PhantomWin 剪贴板零污染约束。

### 问题 5：目标应用是否必须在子会话内单独重启实例

- **判定**：**Fail（是，必须单独重启实例，破坏产品核心假设）**
- **Windows 内核与官方文档依据**：
  1. 在 Windows NT 内核中，进程 `SessionId` 在 `CreateProcess` 创建时写入 `EPROCESS`/Token，**运行期不可跨会话迁移**；`HWND` 严格隶属创建时所在会话的 `WinSta0\Default` 桌面对象，不存在将父会话中已运行的窗口“无感移入”子会话的系统机制。
  2. 因此，用户已经在父会话打开的任何窗口，Tier 4 均**无法直接接管**，必须要求在子会话内重新启动一个全新进程实例。
  3. 微软 Power Automate PiP（Child Session 模式）官方文档明确警告：**Microsoft Office 等应用不能同时在主会话与子会话中打开**；同理，单实例锁软件（微信/IM、银行安全控件、共享 `user-data-dir` 的浏览器、多数单实例 Electron 应用）在子会话重开时会失败或与父会话抢占文件锁；同时系统自启软件会在子会话登录时重复拉起。

### 问题 6：Windows 11 Pro 单机许可条款对该用法的合规性结论

- **判定**：**Conditional（严格限单人本地原生 API 单子会话时原则上兼容；多用户并发、远程复用、无人值守服务化或二进制绕过均明确违规）**
- **本机许可文本与官方条款核查**：
  1. **本机许可实证**：本机激活形态为 `Windows(R), Professional edition` / `VOLUME_MAK channel`（`LicenseStatus = 1`），系统内置两套适用文本：
     - 零售/OEM 默认条款 [en-US license.rtf](C:/Windows/System32/en-US/Licenses/_Default/Professional/license.rtf) 与 [zh-CN license.rtf](file:///C:/Windows/System32/zh-CN/Licenses/_Default/Professional/license.rtf)（Last updated April 2024）；
     - 批量许可引导条款 [en-US Volume license.rtf](C:/Windows/System32/en-US/Licenses/Volume/Professional/license.rtf) 与 [zh-CN Volume license.rtf](file:///C:/Windows/System32/zh-CN/Licenses/Volume/Professional/license.rtf)（受组织批量许可协议及 Microsoft `Product Terms` 约束）。
  2. **关键限制条款逐条摘核**：
     - **§2.a 许可（单人同时使用）**：*"we grant you the right to install and run one instance of the software on your device (the licensed device), **for use by one person at a time**"*（中文版：「授予您在您的设备（许可设备）上安装并运行该软件的一个实例的权利，**一次供一人使用**」）。
     - **§2.c(iv)–(v) 禁止规避与禁止多用户服务化**：明确禁止 *"work around any technical restrictions or limitations in the software"*（不得使用 RDP Wrapper 或修改 `termsrv.dll` 绕过单会话限制），禁止作为服务器运行或 *"make the software available for simultaneous use by more than one user over a network"*。
     - **§2.d(ii) 禁止多路复用池化**：*"Hardware or software you use to multiplex or pool connections, or reduce the number of devices or users that access or use the software, does not reduce the number of licenses you need."*
     - **§2.d(v) 远程访问**：仅限每 90 天不超过一次指定的单个物理使用人远程访问，或其他用户在不同时间（非同时）从已各自拥有同级或更高版 Windows 许可的设备接入。
     - **微软官方多并发授权架构（Product Terms）**：多用户并发桌面仅在 **Windows Server + RDS CALs** 或云端 **Azure Virtual Desktop (`Windows 11 Enterprise multi-session`)** 中合法授权；客户端版 Windows 11 Pro 不支持本地多用户并发或将单机作为无人工交互的多客户端代理宿主。
  3. **合规边界区分**：
     - **允许边界**：同一名物理使用人在本地交互期间，使用微软原生 `WTSEnableChildSessions` 启动至多 1 个辅助子会话（类似微软自家 Power Automate PiP 对 Windows 11 Pro 的官方支持口径），且无网络多用户共享、无修改 `termsrv.dll`。
     - **违规红线**：若扩展为多用户并发、>1 个子会话、脱离该单个物理使用人的远程代理/无人值守自动化服务化（Unattended RPA / 服务器化共享），或任何对 `termsrv.dll`/并发会话限制的篡改绕过，则**明确构成 EULA 与 `Product Terms` 违约**；且在本机 `VOLUME_MAK` 企业批量许可下，跨会话无人值守自动化亦需额外核对组织企业协议与自动化附加许可。

---

## 汇总矩阵与后续建议

| 序号 | 评估项 | 状态 | 关键依据 |
| :---: | :--- | :---: | :--- |
| 1 | `WTSEnableChildSessions` 现状与权限 | **Blocked** | 默认禁用；Medium-IL 写注册表被拒，启 `TermService` 报 `ERROR_ACCESS_DENIED (5)` |
| 2 | 本机凭据建立回环子会话能力 | **Blocked** | 开关/服务未开；本机 `MicrosoftAccount` 无密码 (`PasswordRequired=False`) + `CloudAP` + PIN 存在认证弹窗门槛 |
| 3 | 客户端最小化/断连后持续渲染与输入 | **Fail** | 未配 `SuppressWhenMinimized`，默认最小化冻结；断连后渲染确定停止（注册表对断连无效） |
| 4 | 父子会话共存与零抢焦点 | **Conditional** | 上限仅 1 个子会话；需维护父会话 ActiveX 宿主窗且默认共享剪贴板 |
| 5 | 目标应用是否必须单独重启实例 | **Fail** | 内核 `SessionId` 不可迁移，必须重启实例；Office/单实例应用冲突 |
| 6 | Windows 11 Pro 单机许可合规性 | **Conditional** | 仅限同一自然人本地原生单子会话；多用户/并发/无人值守服务化/改 `termsrv.dll` 均违规 |

**结论**：严格遵循 `docs/phantomwin-final-plan.md` §3.8「六项全过记为做，任一不过或权限/许可受阻则客观记为不做并关闭议题」原则，**Tier 4 子会话路线正式判定为「不做」并关闭议题**。建议 PhantomWin 继续聚焦 M1–M3 同一交互会话内的受权应用后台化路线（UIA + WGC/OCR + 受控 Win32 消息/托管 CDP 适配器）。
