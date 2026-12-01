# PhantomWin「自我进化与自我更新」多方架构研讨纪要与演进路线图

> **研讨形式**：两轮双盲 + 交叉辩论（Round 1 独立盲审代码库 → Round 2 针对 5 大核心分歧交叉反驳与收敛）  
> **参会三方**：
> - **Claude Opus**（CUA 产品架构与安全红队首席专家）
> - **OpenAI Codex**（Windows 系统工程、可靠性与发布架构首席专家）
> - **Antigravity**（主持人、代码基线核查与架构裁决）
>
> **基线提交**：`034d5de`（`kupakupar/phantom-win` 公开初始基线，仅只读分析，未修改代码）

---

## 1. 一句话终极共识

**PhantomWin 的「自我进化」边界是确定性地复用并安全自校准已验证路径，而不是让底层执行器替代大模型做开放决策；「自我更新」边界是用户显式触发、进程外完成、经密码学验签与握手门禁后原子切换配置，而 `PhantomWin.Host` 自身必须永葆「零出站外网」。**

---

## 2. 三方一轮直达的六大硬共识

以下 6 点由 Claude Opus 与 OpenAI Codex 在盲审阶段**各自独立得出且 100% 一致**，经主持人核对源码后确立为不可动摇的工程基线：

1. **`PhantomWin.Host` 严守绝对零外网边界**
   - 现状核查：`src/` 中唯一的 `HttpClient` 位于 `Win32ProcessBackend.cs:967`，仅用于连接本机回环 CDP 端口。
   - 裁决：绝不在 `Host` 内嵌自动下载、热更新或联网检测逻辑；自更新必须收口在用户显式运行的独立外置更新器（`check` / `upgrade` / `rollback`），运行中的 Host 与 Worker 继续服务旧会话，直到 MCP 客户端下次重连。
2. **现行 `scripts/publish-plugin.ps1` 存在两处需立刻修复的 P0 缺陷**
   - **半删旧版风险**：`publish-plugin.ps1:110-138` 先对 `bin` 执行 `Remove-Item -Recurse -Force`，若旧 `PhantomWin.Host.exe` 锁文件，递归删除可能已删掉部分未锁定的 DLL 才抛异常，导致运行中的旧 Host 无法重启 Worker。必须改为**永远先部署到全新不可变目录 `bin-<ver>-<sha8>`**，核验通过后再切换配置，最后独立回收无进程占用的旧目录（禁用 NTFS 目录联结热切换）。
   - **非原子写配置**：`Write-PluginMcpConfig`（`publish-plugin.ps1:89`）直接调用 `File.WriteAllText`，写入中断会留下截断的 `mcp_config.json`。必须改为同目录写临时文件、刷盘、合并保留用户自定义 `env` 字段，再以原子替换（`ReplaceFileW` / `File.Move(..., overwrite)`）落盘。
3. **`LearnedStore` 必须永久保持「单向从严（负向只读拒绝）」不变量**
   - 现状核查：`LearnedStore.LoadFromDiskLocked`（`src/PhantomWin.Guard/LearnedStore.cs:405-410`）在读盘时将所有条目强制归并为 `AdmissionState.Rejected`，确保即便本地文件被篡改也绝无可能凭空写进「放行」记录。
   - 裁决：任何正向经验或过程记忆都**严禁混入 `LearnedStore` 或提升 `AdmissionTable` 准入等级**（`Rejected` 永久优先，`Unverified` 保持未验证语义）。
4. **Playbook 复用 `run_flow` 执行器且享有「零安全特权」**
   - 将 `PhantomWinMcpTools.Flow.cs` 中的步骤循环抽离为 `ExecuteFlowStepsCoreAsync`，Playbook 回放与常规 `run_flow` 共用同一执行内核，Worker 对 Playbook 完全无感知。
   - 回放的每一步都必须实时重走 Host 全套安全守卫（窗口授权、`HardDenyList`、UIPI、`ES_PASSWORD`、`SiteAllowlist`、`CircuitBreaker`、`CanSwallowOptionalFailure` 白名单），`ConfirmToken` 绝不落盘，`Permissive` 模式下禁止自动回放 `Destructive` 类 Playbook。
5. **GitHub CI 两处 UIA 失败的精确诊断与顺带挖出的生产级隐患**
   - **`tests/PhantomWin.Tests.Unit/UiaTests.cs:639`**（快路径命中 `Expected: 1, Actual: 0`）：`ExecuteAsync` 派发后同步失效缓存，`RefreshSubscribedCacheAsync` 属尽力预刷，慢机（2 核 CI VM）上 WPF 跨进程 UIA 通知晚到会导致 `SubtreeEventCache.TryReuseOrRefresh` 安全退回全量遍历。测试不应把跨进程事件投递时序写死为必中快路径（改由受控测试钩子单测快路径命中/脏版本退回，集成测试断言快照不混合）。**额外发现的真实竞态**：外部编辑先于 UIA 回调到达时，`TryReuseOrRefresh` 可能拼出新 `Edit` 值 + 旧兄弟标签的混合快照，应在其发现实时值与基线不同时丢弃副本并整树重读。
   - **`tests/PhantomWin.Tests.Unit/UiaTests.cs:771`**（`实际耗时 974ms` vs `< 700ms`）：用墙钟绝对耗时验证隔离性，且第 712 行 `bgRelease.Wait(1200)` 会自行超时放开。应删除 `< 700ms` 墙钟阈值，改用显式释放门闩 + `bCompletedTicks < aCompletedTicks` + `EscapeRouteCount >= 3` 证明因果隔离，外层设兜底看门狗并在 `finally` 释放。**额外发现的真实生产隐患**：`UiaEngine.InvokeForegroundForTargetAsync`（`UiaEngine.cs:1264`）在持有 `_routeLock` 时调用 `GetOrCreateEscapeThreadLocked`，而 `UiaThread` 构造器同步等待 `_ready`（`UiaThread.cs:59`），存在冷启动队头阻塞风险，应把单次逃生线程初始化移出锁外并支持取消。
6. **在 Playbook 之前先拿下「免费」的低延迟红利**
   - `TreeReader.CreateReadOutcome` 已计算树差量但 `UiaEngine.ObserveTreeAsync` 与 `Flow.cs:847` 未接通 `sinceSnapshotId`；接通受控增量树差量可直接大幅削减 Observe Token。
   - `run_flow` 失败时附带脱敏精简交互树 + 有效 `frameId` + 安全续跑令牌，配合 `wait` 声明式 `expectState.anyOf`，可直接砍掉 LLM「失败 → 重新观察 → 重规划」整轮等待。

---

## 3. 五大核心分歧与交叉辩论收敛表

Round 1 暴露出 5 项实质架构分歧，经 Round 2 三方交叉反驳，全部达成收敛或明确为可配置策略开关：

| 议题 | Claude Opus (R1 → R2) | OpenAI Codex (R1 → R2) | 最终三方收敛裁决 |
| :--- | :--- | :--- | :--- |
| **1. MCP 工具面数量与模块归属** | R1 提议扩为 14 工具、存 `Guard` → **R2 撤回**，认同零膨胀，提出只读查询进 `inspect_window_profile`，保存/回放走 `run_flow` 版本化信封 | 坚持守住 `ArchitectureTests.cs:492` 锁定的 **9 工具契约**，`PlaybookStore` 归 `Host`，`stepsJson` 支持版本化对象；版本由 `serverInfo.version` 暴露 | **保持 9 工具零膨胀**：`PlaybookStore` 归属 `Host`（同级 `OperationLedger`）；只读 Playbook 发现挂进 `inspect_window_profile`（及可选 MCP Resource）；`save / replay / forget` 通过 `run_flow.stepsJson` 版本化信封 `{"v":2,"op":...}` 兼容旧数组；构建号走标准 MCP `serverInfo.version`。补架构测试禁止 `PlaybookStore` 调用 `Guard` 写接口与 `ConfirmTokenStore`。 |
| **2. 防投毒入库、参数化、DPAPI 与正向学习** | 坚持 `save` 只能引用 `OperationLedger` 真实成功 `operationId`；**R2 撤回 DPAPI**（同账户进程可重封）；支持白名单文本参数槽；正向排序放末期 | **R2 吸纳 Ledger-only 固化**，并指出 `Flow.cs:1102` 需先补逐步终态账本回执，拒绝含跳过/未知结果的流程入库；主张**首版砍掉正向排序旁文件**；保留 DPAPI 封装 | **Ledger-only 固化 + 白名单参数槽 + 暂缓正向排序**：先给 `run_flow` 补逐步终态回执；`save` 仅接受当前会话 `status=Ok` 且无跳过/无未知结果的 `operationId`，并需本地可信摘要确认；仅允许对文本/查询字段声明类型化参数槽（严禁参数化 `elementRef`/`cssSelector`/`targetUrl`/坐标/`action`）。**首版不做正向排序旁文件**（待遥测证明确有收益再在末期按「仅同级排序」落地）。存储格式（明文可读 JSON vs DPAPI 封装）作为拍板开关供选择。 |
| **3. 自绘 / 游戏启动器无 UIA 窗口的锚点与安全** | **R2 撤回裸 `rel(fx,fy)` 自动点击**，提出三级策略：实时观察照旧、回放坐标需「画像+尺寸+OCR 匹配+局部视觉相似度+执行后校验」全过、漂移必走确认 | 坚持裸 `rel` 仅作 ROI 观察标点，绝不盲点；主张能同次校验身份（UIA / 受管 CEF DOM）才自动回放，纯 DirectX/自绘画面跑到标点由用户点击或确认 | **4 级锚点退化链 + 裸坐标零盲点 + 视觉回放策略开关**：退化顺序 `AutomationId+Type+祖先 → 唯一 Name+Type+祖先 → OCR+相对矩形+局部视觉锚点 → rel(仅限标点)`。漂移或 `rel` 级一律停步返回 `ERR_STALE_TARGET`；OCR 命中 `confirmKeywords` 在任何模式下均强制二次确认。对于「多条件全过的 OCR 视觉点击」提供策略开关：`verified_ocr`（默认：画像+尺寸/DPI+唯一 OCR 文本+局部图像相似度+后置 `verifyVisualDelta` 五重验证通过后自动回放，兼顾游戏启动器提速）vs `confirm_only`（最严：非 UIA/DOM 画面到点暂停等用户确认）。 |
| **4. 零依赖发布签名信任根与激活门禁** | R1 主张 Sigstore → **R2 吸纳内置公钥验 `manifest.sig`**（选 Windows/.NET 原生支持的 **ECDSA P-256 或 RSA-PSS + SHA-256**，不用 BCL 缺失的 Ed25519），Sigstore 留作 CI 审计附产；强背书激活门禁并补清 `PHANTOMWIN_WORKER_PATH` 漏洞 | 坚持离线私钥签 `manifest.sig` + 更新器内置公钥（防止 GitHub 账号/CI 凭据单点失守），反对将工作流身份作唯一信任根；提出候选 Host MCP 握手 + Worker `Ping` 激活门禁；P0 不强制购买 Authenticode | **双层信任 + 强制激活门禁**：Windows 零依赖更新器内置双公钥（`keyId` 轮换）以原生 .NET/PowerShell 验签分离签名 `manifest.sig`（ECDSA P-256 / RSA-PSS + SHA-256）+ 单调版本号防降级 + SHA-256/字节大小/每跳白名单/ZipSlip 校验；CI 同步产出 GitHub Artifact Attestation 供供应链审计，P0 暂不购 Authenticode 证书。激活前在隔离状态目录清空 `PHANTOMWIN_WORKER_PATH`、显式绑定候选 Worker，跑完 MCP `initialize → tools/list` 与 `Worker Ping`（核对同构建号与 IPC 版本）才原子切配置，切后复验失败自动回滚。 |
| **5. 阶段推进顺序** | **R2 吸纳 Codex 主干顺序**（CI 绿灯与发布/更新通道先于 Playbook），同时坚持把小改高收益的 `run_flow` 失败续跑上下文提前 | **R2 全面吸纳** `run_flow` 失败续跑上下文（并加绑定窗口代际/Worker 纪元的一次性安全续跑令牌，防重复派发未知结果步）与 `expectState.anyOf` | **四阶段递进（P0 → P1 → P2 → P3）**：先把 CI 修绿、补齐发布地基与 `v1.0.0` 带签 Release，紧接着同步交付「直接砍思考延迟的 MCP 提速」与「显式外置更新器」，随后上线「Ledger-only Playbook 引擎」，最后视实测数据演进正向排序与高并发让出。 |

---

## 4. 收敛后的四阶段演进路线图

```mermaid
flowchart LR
    P0["Phase 0：CI 修绿与发布地基<br/>UIA 竞态/门闩 + publish 原子化 + v1.0.0 签名 Release"]
    P1["Phase 1 (V4.2)：降延迟 + 显式自更新<br/>树差量 + 失败续跑 + anyOf + 独立 Updater CLI"]
    P2["Phase 2 (V4.3)：Playbook 过程记忆<br/>Host PlaybookStore + 9 工具契约 + Ledger-only + 锚点自愈"]
    P3["Phase 3 (V5.0)：遥测自校准<br/>受限正向排序 + 长 WaitFor 分片 + 按需自包含/签名"]

    P0 --> P1 --> P2 --> P3
```

### Phase 0 — CI 修绿与发布地基（立即可做，低风险高确定性）
- **修复 2 处 CI UIA 失败与 2 处生产隐患**：
  - `UiaTests.cs:639` 与 `SubtreeEventCache.TryReuseOrRefresh`：实时值偏离基线时整树重读杜绝混合快照；集成测试验证一致性，快路径命中改用确定性测试钩子覆盖。
  - `UiaTests.cs:771` 与 `UiaEngine.cs:1264`：消除 `< 700ms` 墙钟断言与 `Wait(1200)` 自动放行，改用因果门闩证明隔离；将逃生线程初始化移出 `_routeLock` 并支持取消。
- **修复 `scripts/publish-plugin.ps1` 现存缺陷**：
  - 永不递归删除在用 `bin`，始终落盘不可变 `bin-<ver>-<sha8>` 目录后再切换；`mcp_config.json` 改为临时文件刷盘 + 保留用户字段 + 原子替换。
- **协议与账本前置补齐**：
  - 统一 `Host`（MCP `serverInfo.version`）与 `Worker`（`IpcMethod.Ping`）的构建版本与 IPC 协议号，消除 `Program.cs:54-71` 写死版本号；
  - 校验发布模式下 `WorkerSupervisor` 路径覆盖策略，避免误加载旧版或源码开发构建；
  - 为 `PhantomWinMcpTools.Flow.cs:1102` 补齐逐步终态回执（派发、确认、跳过状态）。
- **自动化发布流水线**：
  - 新增 `.github/workflows/release.yml`（tag 触发、复用 CI 门禁、生成 `win-x64` 压缩包 + `manifest.json` + 分离签名 `manifest.sig` + 可选 GitHub Attestation），正式发布带签名的 **`v1.0.0`** Release。
- **验收标准**：GitHub Actions `windows-latest` 连续 10 次全绿；`v1.0.0` Release 资产、SHA-256 与签名全部校验通过。

### Phase 1（V4.2）— 立竿见影降思考延迟 + 外置显式安全更新器
- **三项高杠杆 MCP/IPC 降延迟优化**：
  1. **接通 UIA 增量树差量**：打通 `TreeReader.CreateReadOutcome` 到 `Contracts.Ipc` 及 `Flow.cs` 的 `sinceSnapshotId` 有界差量传输（窗口代际/Worker Epoch/查询范围完全匹配时才发差量，否则回落整树）。
  2. **`run_flow` 失败返回安全续跑上下文**：失败时附带脱敏精简交互树（`interactiveOnly` ≤40 节点）、有效 `frameId` 及短期一次性续跑令牌（绑定计划哈希、窗口代际、Worker 纪元与已确认前缀；仅确认未派发步可直接重试，已派发未知结果步先做只读核对）。
  3. **`wait` 声明式到达态 `expectState.anyOf`**：共用单个等待预算，一次返回命中分支，替代「等待 → 截图 → 模型判断」循环。
  4. **端到端耗时分层埋点**：区分 IPC 排队、UIA/抓屏、编码与客户端两次调用间隔，用实测数据驱动后续优化。
- **外置显式安全更新 CLI（`scripts/update-plugin.ps1`：`check` / `upgrade` / `rollback`）**：
  - 零外部依赖 PowerShell + .NET 原生密码学（ECDSA P-256 / RSA-PSS + SHA-256）验签 `manifest.sig`（内置双公钥支持 `keyId` 轮换）；
  - 完整继承 HTTPS + 每跳 GitHub 重定向白名单 + 单调版本号防降级 + SHA-256/字节大小双校验 + ZipSlip/符号链接/炸弹拦截；
  - **强制激活门禁**：先于隔离状态目录、清空 `PHANTOMWIN_WORKER_PATH` 并绑定候选 Worker 启动新 Host，限时通过 MCP `initialize → tools/list` 与 `Worker Ping`（构建号/IPC 版本一致）后才原子切 `mcp_config.json`，切后复验失败立即回滚；
  - 兼容多客户端配置目标（默认插件目录、显式配置路径），独立垃圾回收无进程占用的历史 `bin-*` 目录。

### Phase 2（V4.3）— 有界过程记忆 Playbook 引擎
- **零工具膨胀接入**：
  - `PlaybookStore` 落地于 `Host`（复刻原子锁写盘骨架，有界容量如 128–256 条 / 256 KiB–1 MiB，支持过期与连败隔离）；
  - 保持 9 工具签名不变：`inspect_window_profile` 附带当前窗口画像命中的只读 Playbook 列表；`run_flow.stepsJson` 扩展版本化信封 `{"v":2,"op":"save|replay|forget",...}`；
  - 抽离 `ExecuteFlowStepsCoreAsync`，Playbook 回放与常规流程走同一路径。
- **防投毒与安全自愈机制**：
  - **Ledger-only 固化**：仅允许引用当前会话 `OperationLedger` 中 `status=Ok` 且无跳过、无 `UnknownOutcome`、后置条件已证实的 `operationId`，经本地规范化摘要确认后保存；
  - **白名单参数槽**：仅限文本/查询类字段（带长度/正则/枚举校验），严禁参数化动作类型、URL、选择器、元素引用或坐标；
  - **4 级锚点与自绘窗口策略**：`AutomationId+Type+祖先 → 唯一 Name+Type+祖先 → OCR+相对矩形+局部视觉锚点 → rel(仅标点)`；应用版本升级自动转 `dormant`，连续漂移隔离并仅生成候选修订待人工批准后启用。
- **验收标准**：红队回归测试全绿（窗口标题注入、篡改文件、Permissive 模式下回放高危动作、确认令牌复用、漂移零派发全部拦截）；真实重复多步启动器场景显著削减 LLM 思考轮次与总耗时。

### Phase 3（V5.0）— 遥测驱动的自校准与生态扩展（按需启动）
- 仅在实测遥测证实存在同级通道频繁试错时，于 `Guard` 旁文件引入有界正向排序统计（带画像哈希、构建号与衰减，单测锁死绝不覆盖 `Rejected`、绝不抬升 `Unverified`）。
- 若 IPC 分层埋点显示长 `WaitFor` 确引起 `Worker/Program.cs:158` `RunFrameLoopAsync` 明显排队阻塞，再对只读等待引入分片让出（保留同窗写序与全局焦点约束）。
- 按开源社区需求决定是否增发 `--self-contained true` 免运行时安装版及购买 Authenticode 代码签名证书。

---

## 5. 不可逾越的安全红线与「坚决不做」清单

### 安全红线（Must NEVER Happen）
1. **绝不让 `PhantomWin.Host` 联网下载或覆盖自身**，也不允许以 NTFS 目录联结热切运行中二进制。
2. **绝不让任何自动学习结果覆写 `LearnedStore` 的 `Rejected` 或把 `Unverified` 自动抬升为 `Admitted`**。
3. **绝不允许 Playbook 绕过任何 Host 守卫、持久化 `ConfirmToken`、或在 `Permissive` 模式下自动回放 `Destructive` 流程**。
4. **绝不允许从窗口标题/OCR/DOM 自动归纳并静默入库 Playbook**，也不允许裸相对坐标在无身份与视觉验证下盲点派发。
5. **绝不允许未通过签名校验或候选 Host/Worker 握手门禁的版本切换生效配置**。

### 坚决不做的反过度工程清单（Explicit Non-Goals）
- ❌ 嵌入式向量库 / Embedding 语义检索 Playbook（按窗口画像 + 名称匹配即可，语义留给 LLM）。
- ❌ 在 Playbook 中造条件分支/循环/脚本语言 DSL（线性 24 步 + `optional` + 白名单参数槽已足够）。
- ❌ 云端同步或社区自动拉取他人 Playbook（防止本地提示词投毒放大为供应链投毒）。
- ❌ 靠拍脑袋调高固定毫秒阈值（如把 `< 700ms` 改成 `< 3000ms`）来敷衍 CI 时序脆弱性。
- ❌ 为追求「全自动」而牺牲可审计性（如静默后台升级、自动修改用户外部客户端配置）。

---

## 6. 已拍板的 4 个关键决策开关（2026-12-02 确认生效）

以下 4 项决策已确认全部按推荐方案执行：

1. **首个开工范围**：**选项 A** — 先落地完整 **Phase 0（CI 修绿 + `publish-plugin.ps1` 原子化修复 + Host/Worker 版本与流程逐步回执 + 离线签名与带签 `v1.0.0` Release）**，再顺序推进 Phase 1 → Phase 2。
2. **自绘 / 游戏启动器窗口 OCR 视觉回放策略**：**选项 A** — 默认 `verified_ocr`（画像 + 尺寸/DPI + 唯一 OCR + 局部视觉相似度 + 后置变化五重校验通过且未命中高危词时自动回放；漂移或裸坐标必停步确认）。
3. **发布签名私钥管理方式**：**选项 A** — 离线生成 ECDSA P-256 私钥并仅保存在仓库外部受限目录，仅公钥写入仓库 `plugin/release-keys.json`；CI 产出 Draft Release 与 GitHub Artifact Attestation，维护者离线签出 `manifest.sig` 验签通过后上传并正式发布。
4. **`playbooks.json` 本地存储形态**：**选项 A** — 明文可读 JSON + 零特权回放校验（透明易审计、易手工清理）。
