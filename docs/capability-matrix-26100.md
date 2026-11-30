# Windows 11 24H2 (Build 26100) 实机能力探针矩阵

- **采集时间 (UTC)**：2026-11-26T10:30:11.8239164+00:00
- **系统版本**：Windows 10 Pro / `26100.8246 (Session=1, Desktop=Default)` (X64)
- **运行时**：.NET 10.0.15
- **GPU 驱动**：GameViewer Virtual Display Adapter (15.6.5.199)
- **DPI 环境**：SystemDPI=96
- **当前桌面**：`Default`（是否交互式 `WinSta0\Default`：True）

## 探针结果总表 (P-01 ~ P-10)

| 编号 | 探测项目 | 状态 | 耗时 (ms) | 摘要 |
| :--- | :--- | :--- | ---: | :--- |
| `P-01` | 多框架×Pattern×状态焦点副作用矩阵 | **PASS** | 20803.5 | 完成 36 格探测：语义成功 26，不支持/失败 10，硬件输入污染 0（交互Default=True） |
| `P-02` | 最小化与离屏状态下 UIA 树可读与更新探测 | **PASS** | 3168.7 | 6/6 格在最小化/离屏状态下保持 UIA 树可读并反映状态更新 |
| `P-03` | 系统靶（记事本/计算器UWP/Edge）只读树探测 | **PASS** | 393.3 | 发现并只读探测 1/3 个系统目标 |
| `P-04` | 窗口销毁重建与 HWND 身份校验 | **PASS** | 375.1 | 旧句柄 0x60306F2 已失效，同进程新句柄 0xEC0EF0 世代切换正常 |
| `P-05` | Provider 阻塞 10s 超时与强杀工作进程恢复 | **PASS** | 1522.7 | Worker 在 1086ms 结束 (exited=True, killed=False)，健康查询恢复=True |
| `P-06` | WGC × 多框架 × 多状态抓帧与偏移探测 | **PASS** | 12077.6 | WGC 在 12 个组合中成功抓帧 8/12（含 DirtyRegionMode24H2=True） |
| `P-07` | 无包身份进程 WGC IsBorderRequired=false 实测 | **PASS** | 250.3 | 无包身份进程 IsBorderRequired 存在=True，尝试设 false 后读取值=False，抓帧=True |
| `P-08` | 自包含无包身份 Windows.Media.Ocr (zh-Hans) 实测 | **PASS** | 4016.8 | 自包含无包身份成功创建 zh-Hans OCR 引擎并正确识别中英文本 (source=wgc, 66.5ms) |
| `P-09` | 宿主前台环境只读观测 | **PASS** | 0.0 | 只读观测成功：当前前台 HWND=0x2550B7E (PID=33688) |
| `P-10-focus-bounce` | 阴性对照：focus-bounce | **PASS** | 2567.0 | Witness 成功捕获阴性对照 'focus-bounce' (fg=3, focus=3, clip=0, sentinel=2) |
| `P-10-delayed-modal` | 阴性对照：delayed-modal:800 | **PASS** | 3181.1 | Witness 成功捕获阴性对照 'delayed-modal:800' (fg=2, focus=3, clip=0, sentinel=2) |
| `P-10-clipboard-write` | 阴性对照：clipboard-write | **PASS** | 2566.2 | Witness 成功捕获阴性对照 'clipboard-write' (fg=1, focus=1, clip=1, sentinel=0) |

## P-01 准入能力矩阵预览

| 框架 | 控件 | 动作 | 窗口状态 | 准入状态 | 说明 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `Win32Raw` | `Button` | `Invoke` | `Occluded` | **Rejected** | 副作用或失败: fg=1, focus=2, cursor=0, clip=0, sentinel=True; count:0 -> count:1 |
| `Win32Raw` | `Edit` | `SetText` | `Occluded` | **Admitted** | Default 桌面零侵入通过 (16.3ms, 0 fg/focus/cursor/clip): readback='后台测试🚀' |
| `Win32Raw` | `CheckBox` | `Toggle` | `Occluded` | **Rejected** | 副作用或失败: fg=0, focus=1, cursor=0, clip=0, sentinel=False; ToggleState_Off -> ToggleState_On |
| `Win32Raw` | `ListItem` | `Select` | `Occluded` | **Rejected** | 副作用或失败: fg=0, focus=1, cursor=0, clip=0, sentinel=False; IsSelected=True |
| `Win32Raw` | `ComboBox` | `Expand` | `Occluded` | **Admitted** | Default 桌面零侵入通过 (307.4ms, 0 fg/focus/cursor/clip): expand=ExpandCollapseState_Expanded, collapse=ExpandCollapseState_Collapsed |
| `Win32Raw` | `Pane` | `Scroll` | `Occluded` | **Rejected** | 控件/Pattern 不支持: 无支持 ScrollPattern 的滚动容器 |
| `Win32Raw` | `Button` | `Invoke` | `Minimized` | **Admitted** | Default 桌面零侵入通过 (91.1ms, 0 fg/focus/cursor/clip): count:0 -> count:1 |
| `Win32Raw` | `Edit` | `SetText` | `Minimized` | **Admitted** | Default 桌面零侵入通过 (14.3ms, 0 fg/focus/cursor/clip): readback='后台测试🚀' |
| `Win32Raw` | `CheckBox` | `Toggle` | `Minimized` | **Admitted** | Default 桌面零侵入通过 (46.1ms, 0 fg/focus/cursor/clip): ToggleState_Off -> ToggleState_On |
| `Win32Raw` | `ListItem` | `Select` | `Minimized` | **Rejected** | 副作用或失败: fg=0, focus=1, cursor=0, clip=0, sentinel=False; IsSelected=True |
| `Win32Raw` | `ComboBox` | `Expand` | `Minimized` | **Admitted** | Default 桌面零侵入通过 (305.9ms, 0 fg/focus/cursor/clip): expand=ExpandCollapseState_Expanded, collapse=ExpandCollapseState_Collapsed |
| `Win32Raw` | `Pane` | `Scroll` | `Minimized` | **Rejected** | 控件/Pattern 不支持: 无支持 ScrollPattern 的滚动容器 |
| `WinForms` | `Button` | `Invoke` | `Occluded` | **Admitted** | Default 桌面零侵入通过 (165.1ms, 0 fg/focus/cursor/clip): count:0 -> count:1 |
| `WinForms` | `Edit` | `SetText` | `Occluded` | **Admitted** | Default 桌面零侵入通过 (48.8ms, 0 fg/focus/cursor/clip): readback='后台测试🚀' |
| `WinForms` | `CheckBox` | `Toggle` | `Occluded` | **Admitted** | Default 桌面零侵入通过 (62.0ms, 0 fg/focus/cursor/clip): ToggleState_Off -> ToggleState_On |
| `WinForms` | `ListItem` | `Select` | `Occluded` | **Rejected** | 副作用或失败: fg=0, focus=3, cursor=0, clip=0, sentinel=False; IsSelected=True |
| `WinForms` | `ComboBox` | `Expand` | `Occluded` | **Rejected** | 副作用或失败: fg=0, focus=2, cursor=0, clip=0, sentinel=False; expand=ExpandCollapseState_Expanded, collapse=ExpandCollapseState_Collapsed |
| `WinForms` | `Pane` | `Scroll` | `Occluded` | **Admitted** | Default 桌面零侵入通过 (77.3ms, 0 fg/focus/cursor/clip): scrollY: 0.0% -> 51.5% |
| `WinForms` | `Button` | `Invoke` | `Minimized` | **Admitted** | Default 桌面零侵入通过 (159.6ms, 0 fg/focus/cursor/clip): count:0 -> count:1 |
| `WinForms` | `Edit` | `SetText` | `Minimized` | **Admitted** | Default 桌面零侵入通过 (40.4ms, 0 fg/focus/cursor/clip): readback='后台测试🚀' |
| `WinForms` | `CheckBox` | `Toggle` | `Minimized` | **Admitted** | Default 桌面零侵入通过 (60.4ms, 0 fg/focus/cursor/clip): ToggleState_Off -> ToggleState_On |
| `WinForms` | `ListItem` | `Select` | `Minimized` | **Rejected** | 副作用或失败: fg=0, focus=3, cursor=0, clip=0, sentinel=False; IsSelected=True |
| `WinForms` | `ComboBox` | `Expand` | `Minimized` | **Rejected** | 副作用或失败: fg=0, focus=2, cursor=0, clip=0, sentinel=False; expand=ExpandCollapseState_Expanded, collapse=ExpandCollapseState_Collapsed |
| `WinForms` | `Pane` | `Scroll` | `Minimized` | **Admitted** | Default 桌面零侵入通过 (61.4ms, 0 fg/focus/cursor/clip): scrollY: 0.0% -> 51.5% |
| `Wpf` | `Button` | `Invoke` | `Occluded` | **Admitted** | Default 桌面零侵入通过 (136.5ms, 0 fg/focus/cursor/clip): count:0 -> count:1 |
| `Wpf` | `Edit` | `SetText` | `Occluded` | **Admitted** | Default 桌面零侵入通过 (45.3ms, 0 fg/focus/cursor/clip): readback='后台测试🚀' |
| `Wpf` | `CheckBox` | `Toggle` | `Occluded` | **Admitted** | Default 桌面零侵入通过 (61.6ms, 0 fg/focus/cursor/clip): ToggleState_Off -> ToggleState_On |
| `Wpf` | `ListItem` | `Select` | `Occluded` | **Admitted** | Default 桌面零侵入通过 (46.4ms, 0 fg/focus/cursor/clip): IsSelected=True |
| `Wpf` | `ComboBox` | `Expand` | `Occluded` | **Admitted** | Default 桌面零侵入通过 (151.7ms, 0 fg/focus/cursor/clip): expand=ExpandCollapseState_Expanded, collapse=ExpandCollapseState_Collapsed |
| `Wpf` | `Pane` | `Scroll` | `Occluded` | **Admitted** | Default 桌面零侵入通过 (60.3ms, 0 fg/focus/cursor/clip): scrollY: 0.0% -> 50.0% |
| `Wpf` | `Button` | `Invoke` | `Minimized` | **Admitted** | Default 桌面零侵入通过 (131.9ms, 0 fg/focus/cursor/clip): count:0 -> count:1 |
| `Wpf` | `Edit` | `SetText` | `Minimized` | **Admitted** | Default 桌面零侵入通过 (36.3ms, 0 fg/focus/cursor/clip): readback='后台测试🚀' |
| `Wpf` | `CheckBox` | `Toggle` | `Minimized` | **Admitted** | Default 桌面零侵入通过 (45.6ms, 0 fg/focus/cursor/clip): ToggleState_Off -> ToggleState_On |
| `Wpf` | `ListItem` | `Select` | `Minimized` | **Admitted** | Default 桌面零侵入通过 (47.1ms, 0 fg/focus/cursor/clip): IsSelected=True |
| `Wpf` | `ComboBox` | `Expand` | `Minimized` | **Admitted** | Default 桌面零侵入通过 (154.8ms, 0 fg/focus/cursor/clip): expand=ExpandCollapseState_Expanded, collapse=ExpandCollapseState_Collapsed |
| `Wpf` | `Pane` | `Scroll` | `Minimized` | **Admitted** | Default 桌面零侵入通过 (61.8ms, 0 fg/focus/cursor/clip): scrollY: 0.0% -> 50.0% |

## 探针原始明细

### `P-01` 多框架×Pattern×状态焦点副作用矩阵 (`PASS`)
- `Win32Raw/Occluded/Invoke`: REJECTED(fg=1,focus=2,cursor=0,sentinel=True) count:0 -> count:1
- `Win32Raw/Occluded/SetText`: OK(16.3ms, fg=0, focus=0) readback='后台测试🚀'
- `Win32Raw/Occluded/Toggle`: REJECTED(fg=0,focus=1,cursor=0,sentinel=False) ToggleState_Off -> ToggleState_On
- `Win32Raw/Occluded/Select`: REJECTED(fg=0,focus=1,cursor=0,sentinel=False) IsSelected=True
- `Win32Raw/Occluded/Expand`: OK(307.4ms, fg=0, focus=0) expand=ExpandCollapseState_Expanded, collapse=ExpandCollapseState_Collapsed
- `Win32Raw/Occluded/Scroll`: UNSUPPORTED (无支持 ScrollPattern 的滚动容器)
- `Witness/Win32Raw/Occluded`: events=112, fg=1, focus=4, cursor=0, clip=0, sentinelEvents=2
- `Win32Raw/Minimized/Invoke`: OK(91.1ms, fg=0, focus=0) count:0 -> count:1
- `Win32Raw/Minimized/SetText`: OK(14.3ms, fg=0, focus=0) readback='后台测试🚀'
- `Win32Raw/Minimized/Toggle`: OK(46.1ms, fg=0, focus=0) ToggleState_Off -> ToggleState_On
- `Win32Raw/Minimized/Select`: REJECTED(fg=0,focus=1,cursor=0,sentinel=False) IsSelected=True
- `Win32Raw/Minimized/Expand`: OK(305.9ms, fg=0, focus=0) expand=ExpandCollapseState_Expanded, collapse=ExpandCollapseState_Collapsed
- `Win32Raw/Minimized/Scroll`: UNSUPPORTED (无支持 ScrollPattern 的滚动容器)
- `Witness/Win32Raw/Minimized`: events=106, fg=0, focus=1, cursor=0, clip=0, sentinelEvents=0
- `WinForms/Occluded/Invoke`: OK(165.1ms, fg=0, focus=0) count:0 -> count:1
- `WinForms/Occluded/SetText`: OK(48.8ms, fg=0, focus=0) readback='后台测试🚀'
- `WinForms/Occluded/Toggle`: OK(62.0ms, fg=0, focus=0) ToggleState_Off -> ToggleState_On
- `WinForms/Occluded/Select`: REJECTED(fg=0,focus=3,cursor=0,sentinel=False) IsSelected=True
- `WinForms/Occluded/Expand`: REJECTED(fg=0,focus=2,cursor=0,sentinel=False) expand=ExpandCollapseState_Expanded, collapse=ExpandCollapseState_Collapsed
- `WinForms/Occluded/Scroll`: OK(77.3ms, fg=0, focus=0) scrollY: 0.0% -> 51.5%
- `Witness/WinForms/Occluded`: events=118, fg=0, focus=5, cursor=0, clip=0, sentinelEvents=0
- `WinForms/Minimized/Invoke`: OK(159.6ms, fg=0, focus=0) count:0 -> count:1
- `WinForms/Minimized/SetText`: OK(40.4ms, fg=0, focus=0) readback='后台测试🚀'
- `WinForms/Minimized/Toggle`: OK(60.4ms, fg=0, focus=0) ToggleState_Off -> ToggleState_On
- `WinForms/Minimized/Select`: REJECTED(fg=0,focus=3,cursor=0,sentinel=False) IsSelected=True
- `WinForms/Minimized/Expand`: REJECTED(fg=0,focus=2,cursor=0,sentinel=False) expand=ExpandCollapseState_Expanded, collapse=ExpandCollapseState_Collapsed
- `WinForms/Minimized/Scroll`: OK(61.4ms, fg=0, focus=0) scrollY: 0.0% -> 51.5%
- `Witness/WinForms/Minimized`: events=117, fg=0, focus=5, cursor=0, clip=0, sentinelEvents=0
- `Wpf/Occluded/Invoke`: OK(136.5ms, fg=0, focus=0) count:0 -> count:1
- `Wpf/Occluded/SetText`: OK(45.3ms, fg=0, focus=0) readback='后台测试🚀'
- `Wpf/Occluded/Toggle`: OK(61.6ms, fg=0, focus=0) ToggleState_Off -> ToggleState_On
- `Wpf/Occluded/Select`: OK(46.4ms, fg=0, focus=0) IsSelected=True
- `Wpf/Occluded/Expand`: OK(151.7ms, fg=0, focus=0) expand=ExpandCollapseState_Expanded, collapse=ExpandCollapseState_Collapsed
- `Wpf/Occluded/Scroll`: OK(60.3ms, fg=0, focus=0) scrollY: 0.0% -> 50.0%
- `Witness/Wpf/Occluded`: events=104, fg=0, focus=0, cursor=0, clip=0, sentinelEvents=0
- `Wpf/Minimized/Invoke`: OK(131.9ms, fg=0, focus=0) count:0 -> count:1
- `Wpf/Minimized/SetText`: OK(36.3ms, fg=0, focus=0) readback='后台测试🚀'
- `Wpf/Minimized/Toggle`: OK(45.6ms, fg=0, focus=0) ToggleState_Off -> ToggleState_On
- `Wpf/Minimized/Select`: OK(47.1ms, fg=0, focus=0) IsSelected=True
- `Wpf/Minimized/Expand`: OK(154.8ms, fg=0, focus=0) expand=ExpandCollapseState_Expanded, collapse=ExpandCollapseState_Collapsed
- `Wpf/Minimized/Scroll`: OK(61.8ms, fg=0, focus=0) scrollY: 0.0% -> 50.0%
- `Witness/Wpf/Minimized`: events=103, fg=0, focus=0, cursor=0, clip=0, sentinelEvents=0

### `P-02` 最小化与离屏状态下 UIA 树可读与更新探测 (`PASS`)
- `Win32Raw/minimized`: treeOk=True/True, nodes=22, invokeOk=True, before='count:0', after='count:1'
- `Win32Raw/offscreen`: treeOk=True/True, nodes=22, invokeOk=True, before='count:0', after='count:1'
- `WinForms/minimized`: treeOk=True/True, nodes=40, invokeOk=True, before='count:0', after='count:1'
- `WinForms/offscreen`: treeOk=True/True, nodes=40, invokeOk=True, before='count:0', after='count:1'
- `Wpf/minimized`: treeOk=True/True, nodes=63, invokeOk=True, before='count:0', after='count:1'
- `Wpf/offscreen`: treeOk=True/True, nodes=63, invokeOk=True, before='count:0', after='count:1'

### `P-03` 系统靶（记事本/计算器UWP/Edge）只读树探测 (`PASS`)
- `notepad`: NOT_PRESENT (Desktop=Default, VisibleTopLevel=587)
- `CalculatorApp`: NOT_PRESENT (Desktop=Default, VisibleTopLevel=587)
- `msedge`: hwnd=0x12A12D8, framework=Chromium, treeOk=True, nodes=28, ms=28.4

### `P-04` 窗口销毁重建与 HWND 身份校验 (`PASS`)
- `oldHwnd`: 0x60306F2
- `newHwnd`: 0xEC0EF0
- `oldValidAfterRecreate`: False
- `pidSame`: True
- `startTimeSame`: True

### `P-05` Provider 阻塞 10s 超时与强杀工作进程恢复 (`PASS`)
- `workerDurationMs`: 1086.3
- `exitedWithinUiaTimeout`: True
- `killedByHostAt5s`: False
- `healthyRecoveryOk`: True
- `healthyNodeCount`: 40

### `P-06` WGC × 多框架 × 多状态抓帧与偏移探测 (`PASS`)
- `Win32Raw/occluded`: captured=True, size=786x593, extBounds=786x593, clientOffset=(1,51), nonUniform=True, ms=37.0, driver=Hardware, dirtyMode=True, err=none
- `Win32Raw/minimized`: captured=False, size=146x28, extBounds=146x28, clientOffset=(-7,0), nonUniform=False, ms=1214.6, driver=Hardware, dirtyMode=True, err=首帧超时 (1200 ms)
- `Win32Raw/offscreen`: captured=True, size=786x593, extBounds=786x593, clientOffset=(1,51), nonUniform=True, ms=13.6, driver=Hardware, dirtyMode=True, err=none
- `WinForms/occluded`: captured=True, size=786x593, extBounds=786x593, clientOffset=(1,31), nonUniform=True, ms=17.0, driver=Hardware, dirtyMode=True, err=none
- `WinForms/minimized`: captured=False, size=146x28, extBounds=146x28, clientOffset=(-7,0), nonUniform=False, ms=1211.0, driver=Hardware, dirtyMode=True, err=首帧超时 (1200 ms)
- `WinForms/offscreen`: captured=True, size=786x593, extBounds=786x593, clientOffset=(1,31), nonUniform=True, ms=19.6, driver=Hardware, dirtyMode=True, err=none
- `Wpf/occluded`: captured=True, size=786x593, extBounds=786x593, clientOffset=(1,31), nonUniform=True, ms=15.5, driver=Hardware, dirtyMode=True, err=none
- `Wpf/minimized`: captured=False, size=146x28, extBounds=146x28, clientOffset=(-7,0), nonUniform=False, ms=1214.0, driver=Hardware, dirtyMode=True, err=首帧超时 (1200 ms)
- `Wpf/offscreen`: captured=True, size=786x593, extBounds=786x593, clientOffset=(1,31), nonUniform=True, ms=9.8, driver=Hardware, dirtyMode=True, err=none
- `Canvas/occluded`: captured=True, size=786x593, extBounds=786x593, clientOffset=(1,31), nonUniform=True, ms=12.1, driver=Hardware, dirtyMode=True, err=none
- `Canvas/minimized`: captured=False, size=146x28, extBounds=146x28, clientOffset=(-7,0), nonUniform=False, ms=1212.7, driver=Hardware, dirtyMode=True, err=首帧超时 (1200 ms)
- `Canvas/offscreen`: captured=True, size=786x593, extBounds=786x593, clientOffset=(1,31), nonUniform=True, ms=12.7, driver=Hardware, dirtyMode=True, err=none

### `P-07` 无包身份进程 WGC IsBorderRequired=false 实测 (`PASS`)
- `isBorderRequiredPresent`: True
- `borderAfterSetFalse`: False
- `borderSetError`: none
- `captured`: True
- `error`: none

### `P-08` 自包含无包身份 Windows.Media.Ocr (zh-Hans) 实测 (`PASS`)
- `selfContainedExe`: <repo-root>artifacts\tmp\probe-sc\PhantomWin.Probe.exe
- `engineCreated`: True
- `zhHansSupported`: True
- `frameSource`: wgc
- `recognizedText`: WgcTarget-Canvas-occluded 确 定 提 交 后 台 测 试 PhantomWin 26100 取 消 设 置 中 文 识 别 验 证 count:0
- `durationMs`: 66.5
- `error`: 

### `P-09` 宿主前台环境只读观测 (`PASS`)
- `currentPid`: 30276
- `desktop`: Default
- `foregroundHwnd`: 0x2550B7E
- `foregroundPid`: 33688
- `note`: 仅做只读观测；所有抢焦点 Win32 API 已列入禁止清单

### `P-10-focus-bounce` 阴性对照：focus-bounce (`PASS`)
- `behavior`: focus-bounce
- `interactiveDefaultDesktop`: True
- `witnessForegroundChanged`: 3
- `witnessFocusChanged`: 3
- `witnessClipboardUpdated`: 0
- `witnessHeartbeatCount`: 100
- `sentinelDeactivations`: 2

### `P-10-delayed-modal` 阴性对照：delayed-modal:800 (`PASS`)
- `behavior`: delayed-modal:800
- `interactiveDefaultDesktop`: True
- `witnessForegroundChanged`: 2
- `witnessFocusChanged`: 3
- `witnessClipboardUpdated`: 0
- `witnessHeartbeatCount`: 125
- `sentinelDeactivations`: 2

### `P-10-clipboard-write` 阴性对照：clipboard-write (`PASS`)
- `behavior`: clipboard-write
- `interactiveDefaultDesktop`: True
- `witnessForegroundChanged`: 1
- `witnessFocusChanged`: 1
- `witnessClipboardUpdated`: 1
- `witnessHeartbeatCount`: 100
- `sentinelDeactivations`: 0

---

## M3 适配器与隔离架构结论（OS Build 26100）

### 1. Tier 2：`Win32Msg`（仅标准 Win32Raw `EDIT` / `BUTTON`）
- **准入扩展**：`Win32Raw / Button / Click / Occluded = Admitted` 与 `Win32Raw / Edit / Click / Occluded = Admitted`（仍保留 UIA 基线 `Win32Raw / Button / Invoke / Occluded = Rejected` 防 M0 焦点弹跳回退）。
- **坐标/消息路由**：在标准 Win32 离屏/遮挡条件下通过 `EM_REPLACESEL` / `WM_CHAR`（`SetText`）、`BM_CLICK` / `WM_COMMAND`（`Invoke`）与 `WM_SETCURSOR` + `WM_LBUTTONDOWN`/`WM_LBUTTONUP`（`Click`）完成零前景侵入操作，强制 `ES_PASSWORD` 无条件阻断与窗口几何变化 `ERR_FRAME_STALE` 校验。
- **非 Win32Raw 拒收**：对 `WPF`、`WinUI3`、`UWP`、`WinForms`、`Canvas` 显式拒绝 `ERR_UNSUPPORTED_BACKGROUND`。

### 2. Tier 3：`Chromium CDP`（仅 `launch_managed` 受管浏览器）
- **隔离原则**：常驻独立的 `PhantomWin.Worker --mode browser-host` 进程树，与 UIA/WGC Worker 生命期解耦（杀死 UIA Worker 不中断托管浏览器；存在活跃会话时不触发空闲回收）。
- **站点白名单与反未托管**：未托管常规浏览器保持永久硬拒绝（`ERR_NOT_AUTHORIZED`）；所有受管会话必须提供非空站点白名单且在每次 `act` 前重判导航来源；坐标操作需持有有效且 `FrameTrust == Trusted` 的 `frameId`。
- **可执行文件验签与离线吊销取舍（`WTD_CACHE_ONLY_URL_RETRIEVAL`）**：`ExecutableTrustValidator` 设置 `fdwRevocationChecks = WTD_REVOKE_WHOLECHAIN`（`1`）并结合 `dwProvFlags = WTD_CACHE_ONLY_URL_RETRIEVAL`（`0x1000`）对托管浏览器句柄进行整链 Authenticode 与测试/自签名/已吊销证书校验，同时禁止启动阶段因访问外网 CRL/AIA 超时引发非预期阻塞或隐私外泄；若运行主机长期完全离线且本地吊销缓存从未预热，WinVerifyTrust 将仅依据本地吊销缓存与本地证书库裁决。
- **ZeroIntrusion 豁免边界**：`launch_managed` 在启动浏览器窗口时返回 `mayAffectForeground: true, countsAgainstZeroIntrusion: false`，此豁免仅限显式启动，不放宽日常 `act` 零侵入约束。
- **隔离世界单回合点击与动态 DOM 边界**：`Tier3-ChromiumCDP` 在隔离世界单回合同步原子点击中使用原生 `HTMLElement.prototype.click`（非 `HTMLElement` 回落至 `MouseEvent('click')`），属于脚本触发的合成点击（`isTrusted=false`）且不单独前置 `pointerdown`/`mousedown`；依赖真实 `isTrusted` 鼠标序列或仅由 `pointerdown`/`mousedown` 触发业务状态的控件建议同时提供 `expect` 后置校验或走坐标交互路径（多屏混合 DPI 非零屏幕原点换算关系仍待混合 DPI 交互桌面实测验证）。元素身份键纳入 `innerText` 与 `domPath`，动态刷新节点按 fail-closed 拦截 `ERR_STALE_TARGET`。
- **Shadow DOM 探测与 fail-closed 上限**：closed `ShadowRoot` 受浏览器内核隔离不可穿透，脚本仅观测开放 `shadowRoot` 与 `<slot>` 组合分配链；开放 Shadow 标签与 `<slot>` 转发深度上限 `8` 层（`<= 8` 放行、`>= 9` 拒收 `ERR_SENSITIVE_TARGET`），密码与中心命中深穿深度上限 `32` 层、跨 Shadow 祖先遍历上限 `64` 跳，任一超限均按 fail-closed 拒收。

### 3. Tier 4：孤立桌面/子会话（`WinSta0\...` / WTS 子会话）技术验证结论：**不做，关闭议题**
- **实测结论**（详见 [spikes/tier4-child-session/REPORT.md](../spikes/tier4-child-session/REPORT.md) 与 [spikes/tier4-child-session/Program.cs](../spikes/tier4-child-session/Program.cs)）：
  - 在非管理员标准权限下，通过隐藏第二桌面（`CreateDesktop`）无法替代主交互桌面以“绝对无感知方式”驱动普通三方桌面应用；现代框架（WPF/WinUI3/UWP/DWM）跨桌面渲染与 WGC/UIA 绑定存在严重兼容与句柄隔离壁垒，跨桌面对已有用户前台窗口（`WinSta0\Default`）亦无访问权限。
  - Windows `WTSCreateListener` / Child Sessions (`WinSta#`) 需管理员级 RDP/终端服务配置或系统服务权限，触发 UAC/安全策略并破坏桌面普通软件会话内对象可见性，完全违背“轻量本地 MCP 后台工具”原则。
- **正式工程裁决**：**不做 Tier 4（关闭该议题）**；PhantomWin 全产品范围固定为同一交互式桌面会话内的后台感知（UIA + WGC + OCR）与受控执行（`Tier1-UIA` + `Tier2-Win32Msg` + `Tier3-ChromiumCDP`）。
