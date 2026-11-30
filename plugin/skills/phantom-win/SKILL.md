---
name: phantom-win
description: 使用 PhantomWin 在后台零侵入优先与 CUA 视觉/批处理增强下，高速精准地感知并操控 Windows 桌面窗口。
---

# PhantomWin 后台窗口控制技能（V4）

PhantomWin V4 融合了 Windows 原生 UIA / 零焦点 Win32Msg / CDP 多层后台通道与现代 CUA（Computer-Use Agent）精华能力，实现“看得清、后台稳、连招快、有闭环”的桌面操控。

## 核心工作流（V4 进化架构）

1. **直接启动应用 (`launch_app`)**
   - 在用户真实桌面一步启动桌面应用或打开文件（支持别名如 `wps excel`、`wps`、`excel`、`qq`、`wechat`、`notepad`，以及 exe 名、完整路径、`.lnk`），等待主窗就绪并返回 `windowRef`。
2. **原生多模态观测与 Set-of-Mark (`observe`)**
   - `mode: "som"`（**推荐视觉锚定**）：纯 `.NET 10` 内存渲染高对比度编号边框 `[1][2]...`（UIA 可交互节点优先，不足 3 个自动用 OCR 补位），直接以 MCP 原生 `ImageContentBlock` 输出（默认长边缩放到 `1280px`），后续 `act` 可直接传 `frameId` + `markId` 零算术误差命中。
   - `mode: "image"`：直接附带原生 `ImageContentBlock` 与精确 `imageScale`，大屏窗口自动等比缩放，局部 `region` 裁剪保持高清绑定父帧。
   - `mode: "tree"` / `"hybrid"`：支持 `interactiveOnly: true` 过滤无名布局容器（树体积立减 60%–80%）；`hybrid` 可开启 `includeImage: true` 同步看图；小字号裁剪区自动触发 2x OCR 强化（也可显式传 `upscale2x: true`）。
   - 密码控件始终标记 `isPassword: true` 且 `safeValuePreview: null`。
3. **全能 CUA 动作与显式 `deliveryMode` (`act`)**
   - 完整动作空间：`Invoke`、`SetText`、`Toggle`、`Select`、`Expand`、`Collapse`、`Scroll`、`ScrollIntoView`、`Click`、`PressKey`、`DoubleClick`、`RightClick`、`ScrollWheel`（`wheelDelta` / `wheelDeltaX`）、`Drag`（`toFrameX` / `toFrameY` + `dragSteps` / `dragDurationMs`）、`Hover`、`MiddleClick`。
   - **真后台优先梯度 (`deliveryMode`)**：
     - `auto`（默认）：优先走零焦点 `Tier1-UIA` 与扩展纯后台 `Tier2-Win32Msg`（支持纯后台点击、双击、右键、中键、悬停、滚轮 `WM_MOUSEWHEEL/HWHEEL` 与平滑拖拽），仅在自绘控件不响应后台通道且策略开启 `allowFocusFallback` 时自动毫秒级瞬时聚焦并还回原焦点。
     - `background`：严格零焦点契约，绝不切前景，不支持时明确返回 `ERR_UNSUPPORTED_BACKGROUND`。
     - `foreground`：直达瞬时聚焦通道（适合游戏/画布/自绘网格）。
   - **坐标空间与 SoM 直达**：可直接传 `markId`，或传 `coordSpace: "image"` 使用缩放图坐标由 Host 自动换算回原始帧坐标。
   - **文本投递模式 (`textMode`)**：默认 `KEYEVENTF_UNICODE` 零剪贴板污染、无输入法干扰；仅在显式指定 `textMode: "paste"` 或 `"replace_all_paste"` 时启用“备份原剪贴板 → Ctrl+V 粘贴 → 立即还原剪贴板”高速通道。
   - **动作后视觉闭环**：传入 `verifyVisualDelta: true` 和/或 `returnAfterImage: "roi" | "window"`，同一次返回直接附带像素变化占比 `visualDelta` 与最新结果图，无需额外再调一轮 `observe`。
4. **单次焦点微批处理流水线 (`run_flow`)**
   - 支持最多 16 步：`launch_app`、`find_and_act`、`act`、`wait`、`wait_ms`、`observe`、`switch_window`，同样支持收尾 `verifyVisualDelta` 与 `returnAfterImage`。
   - **自动折叠单次焦点租约**：连续多步直达输入（如 `Click -> wait_ms -> SetText -> PressKey Enter`）自动合并为单次 Worker `ExecuteActionBatch`，全程最多切前 1 次并立即还原原前台窗口与光标。
5. **策略模式配置示例（`%APPDATA%\PhantomWin\policy.json`）**

```json
{
  "schemaVersion": "1.0",
  "mode": "permissive",
  "allowFocusFallback": true,
  "disableConfirmPrompts": true,
  "disableGuardFreeze": true,
  "rules": []
}
```

> 密码框（`ERR_SENSITIVE_TARGET`）、高权 UIPI（`ERR_UIPI_ELEVATED`）与系统黑名单在所有模式下始终硬阻断；如需企业严格模式，将 `"mode"` 改为 `"strict"` 并配置显式 `rules`。
