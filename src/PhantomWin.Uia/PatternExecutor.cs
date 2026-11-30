using System.Runtime.InteropServices;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Operations;
using Windows.Win32.UI.Accessibility;

namespace PhantomWin.Uia;

internal sealed record PatternExecutionOutcome(
    bool Success,
    bool Dispatched,
    ErrorCode Error,
    string Detail,
    ToggleState? BeforeToggleState = null,
    bool SkippedIdempotent = false,
    double? TargetScrollH = null,
    double? TargetScrollV = null);

/// <summary>
/// 纯 UIA Pattern 动作执行器：严禁调用 SetFocus 或模拟键鼠输入，
/// 仅通过 UIA COM Pattern 接口在专用 MTA 线程内完成操作。
/// </summary>
public sealed class PatternExecutor
{
    private const double NoScrollPercent = -1.0;

    internal PatternExecutionOutcome Execute(
        IUIAutomationElement element,
        ActionKind action,
        string? textValue,
        bool? desiredToggle,
        double? scrollH,
        double? scrollV)
    {
        ArgumentNullException.ThrowIfNull(element);

        try
        {
            switch (action)
            {
                case ActionKind.Invoke:
                    return ExecuteInvoke(element);

                case ActionKind.SetText:
                    return ExecuteSetText(element, textValue);

                case ActionKind.Toggle:
                    return ExecuteToggle(element, desiredToggle);

                case ActionKind.Select:
                    return ExecuteSelect(element);

                case ActionKind.Expand:
                    return ExecuteExpandCollapse(element, expand: true);

                case ActionKind.Collapse:
                    return ExecuteExpandCollapse(element, expand: false);

                case ActionKind.Scroll:
                    return ExecuteScroll(element, scrollH, scrollV);

                case ActionKind.ScrollIntoView:
                    return ExecuteScrollIntoView(element);

                default:
                    return new PatternExecutionOutcome(
                        false,
                        false,
                        ErrorCode.ERR_INVALID_ARGUMENT,
                        $"不支持的动作类型: {action}");
            }
        }
        catch (COMException ex)
        {
            ErrorCode mapped = UiaInteropHelpers.MapComException(ex, ErrorCode.ERR_INTERNAL);
            bool dispatched = mapped != ErrorCode.ERR_PATTERN_UNAVAILABLE && mapped != ErrorCode.ERR_ELEMENT_DISABLED;
            return new PatternExecutionOutcome(
                false,
                dispatched,
                mapped,
                $"UIA Pattern {action} 调用抛出 COMException(0x{ex.HResult:X8}): {ex.Message}");
        }
    }

    private static PatternExecutionOutcome ExecuteInvoke(IUIAutomationElement element)
    {
        IUIAutomationInvokePattern? pattern = null;
        try
        {
            if (element.GetCurrentPattern(UIA_PATTERN_ID.UIA_InvokePatternId) is not IUIAutomationInvokePattern p)
            {
                return new PatternExecutionOutcome(false, false, ErrorCode.ERR_PATTERN_UNAVAILABLE, "控件不支持 InvokePattern。");
            }

            pattern = p;
            pattern.Invoke();
            return new PatternExecutionOutcome(true, true, ErrorCode.None, "InvokePattern.Invoke() 已调用。");
        }
        finally
        {
            UiaInteropHelpers.ReleaseComReference(pattern);
        }
    }

    private static PatternExecutionOutcome ExecuteSetText(IUIAutomationElement element, string? textValue)
    {
        if (element.CurrentIsPassword)
        {
            return new PatternExecutionOutcome(false, false, ErrorCode.ERR_SENSITIVE_TARGET, "拒绝向密码控件写入文本。");
        }

        IUIAutomationValuePattern? pattern = null;
        try
        {
            if (element.GetCurrentPattern(UIA_PATTERN_ID.UIA_ValuePatternId) is not IUIAutomationValuePattern p)
            {
                return new PatternExecutionOutcome(false, false, ErrorCode.ERR_PATTERN_UNAVAILABLE, "控件不支持 ValuePattern。");
            }

            pattern = p;
            if (pattern.CurrentIsReadOnly)
            {
                return new PatternExecutionOutcome(false, false, ErrorCode.ERR_PATTERN_UNAVAILABLE, "控件 ValuePattern 为只读。");
            }

            string desired = textValue ?? string.Empty;
            UiaInteropHelpers.WithBstr(desired, bstr => pattern.SetValue(bstr));
            return new PatternExecutionOutcome(true, true, ErrorCode.None, $"ValuePattern.SetValue 已写入 {desired.Length} 个字符。");
        }
        finally
        {
            UiaInteropHelpers.ReleaseComReference(pattern);
        }
    }

    private static PatternExecutionOutcome ExecuteToggle(IUIAutomationElement element, bool? desiredToggle)
    {
        IUIAutomationTogglePattern? pattern = null;
        try
        {
            if (element.GetCurrentPattern(UIA_PATTERN_ID.UIA_TogglePatternId) is not IUIAutomationTogglePattern p)
            {
                return new PatternExecutionOutcome(false, false, ErrorCode.ERR_PATTERN_UNAVAILABLE, "控件不支持 TogglePattern。");
            }

            pattern = p;
            ToggleState before = pattern.CurrentToggleState;
            if (desiredToggle.HasValue)
            {
                ToggleState desiredState = desiredToggle.Value ? ToggleState.ToggleState_On : ToggleState.ToggleState_Off;
                if (before == desiredState)
                {
                    return new PatternExecutionOutcome(
                        true,
                        true,
                        ErrorCode.None,
                        $"Toggle 状态已为目标值 {desiredState}，幂等跳过。",
                        BeforeToggleState: before,
                        SkippedIdempotent: true);
                }
            }

            pattern.Toggle();
            return new PatternExecutionOutcome(
                true,
                true,
                ErrorCode.None,
                $"TogglePattern.Toggle() 已调用（原状态={before}）。",
                BeforeToggleState: before,
                SkippedIdempotent: false);
        }
        finally
        {
            UiaInteropHelpers.ReleaseComReference(pattern);
        }
    }

    private static PatternExecutionOutcome ExecuteSelect(IUIAutomationElement element)
    {
        IUIAutomationSelectionItemPattern? pattern = null;
        try
        {
            if (element.GetCurrentPattern(UIA_PATTERN_ID.UIA_SelectionItemPatternId) is not IUIAutomationSelectionItemPattern p)
            {
                return new PatternExecutionOutcome(false, false, ErrorCode.ERR_PATTERN_UNAVAILABLE, "控件不支持 SelectionItemPattern。");
            }

            pattern = p;
            pattern.Select();
            return new PatternExecutionOutcome(true, true, ErrorCode.None, "SelectionItemPattern.Select() 已调用。");
        }
        finally
        {
            UiaInteropHelpers.ReleaseComReference(pattern);
        }
    }

    private static PatternExecutionOutcome ExecuteExpandCollapse(IUIAutomationElement element, bool expand)
    {
        IUIAutomationExpandCollapsePattern? pattern = null;
        try
        {
            if (element.GetCurrentPattern(UIA_PATTERN_ID.UIA_ExpandCollapsePatternId) is not IUIAutomationExpandCollapsePattern p)
            {
                return new PatternExecutionOutcome(false, false, ErrorCode.ERR_PATTERN_UNAVAILABLE, "控件不支持 ExpandCollapsePattern。");
            }

            pattern = p;
            ExpandCollapseState current = pattern.CurrentExpandCollapseState;
            if (current == ExpandCollapseState.ExpandCollapseState_LeafNode)
            {
                return new PatternExecutionOutcome(false, false, ErrorCode.ERR_PATTERN_UNAVAILABLE, "叶节点不支持展开/折叠。");
            }

            if (expand)
            {
                if (current == ExpandCollapseState.ExpandCollapseState_Expanded)
                {
                    return new PatternExecutionOutcome(true, true, ErrorCode.None, "节点已处于 Expanded 状态。", SkippedIdempotent: true);
                }

                pattern.Expand();
                return new PatternExecutionOutcome(true, true, ErrorCode.None, "ExpandCollapsePattern.Expand() 已调用。");
            }

            if (current == ExpandCollapseState.ExpandCollapseState_Collapsed)
            {
                return new PatternExecutionOutcome(true, true, ErrorCode.None, "节点已处于 Collapsed 状态。", SkippedIdempotent: true);
            }

            pattern.Collapse();
            return new PatternExecutionOutcome(true, true, ErrorCode.None, "ExpandCollapsePattern.Collapse() 已调用。");
        }
        finally
        {
            UiaInteropHelpers.ReleaseComReference(pattern);
        }
    }

    private static PatternExecutionOutcome ExecuteScroll(IUIAutomationElement element, double? scrollH, double? scrollV)
    {
        IUIAutomationScrollPattern? pattern = null;
        try
        {
            if (element.GetCurrentPattern(UIA_PATTERN_ID.UIA_ScrollPatternId) is not IUIAutomationScrollPattern p)
            {
                return new PatternExecutionOutcome(false, false, ErrorCode.ERR_PATTERN_UNAVAILABLE, "控件不支持 ScrollPattern。");
            }

            pattern = p;
            if (!scrollH.HasValue && !scrollV.HasValue)
            {
                return new PatternExecutionOutcome(false, false, ErrorCode.ERR_INVALID_ARGUMENT, "Scroll 动作至少需要指定水平或垂直滚动百分比。");
            }

            if (scrollH.HasValue && (scrollH.Value < 0 || scrollH.Value > 100) && Math.Abs(scrollH.Value - NoScrollPercent) > 0.001)
            {
                return new PatternExecutionOutcome(false, false, ErrorCode.ERR_INVALID_ARGUMENT, $"无效水平滚动百分比: {scrollH.Value}。");
            }

            if (scrollV.HasValue && (scrollV.Value < 0 || scrollV.Value > 100) && Math.Abs(scrollV.Value - NoScrollPercent) > 0.001)
            {
                return new PatternExecutionOutcome(false, false, ErrorCode.ERR_INVALID_ARGUMENT, $"无效垂直滚动百分比: {scrollV.Value}。");
            }

            double hPercent = scrollH ?? NoScrollPercent;
            double vPercent = scrollV ?? NoScrollPercent;

            if (hPercent >= 0 && !pattern.CurrentHorizontallyScrollable)
            {
                return new PatternExecutionOutcome(false, false, ErrorCode.ERR_PATTERN_UNAVAILABLE, "控件不支持水平滚动 (HorizontallyScrollable=false)。");
            }

            if (vPercent >= 0 && !pattern.CurrentVerticallyScrollable)
            {
                return new PatternExecutionOutcome(false, false, ErrorCode.ERR_PATTERN_UNAVAILABLE, "控件不支持垂直滚动 (VerticallyScrollable=false)。");
            }

            pattern.SetScrollPercent(hPercent, vPercent);
            return new PatternExecutionOutcome(
                true,
                true,
                ErrorCode.None,
                $"ScrollPattern.SetScrollPercent({hPercent:F1}, {vPercent:F1}) 已调用。",
                TargetScrollH: hPercent >= 0 ? hPercent : null,
                TargetScrollV: vPercent >= 0 ? vPercent : null);
        }
        finally
        {
            UiaInteropHelpers.ReleaseComReference(pattern);
        }
    }

    private static PatternExecutionOutcome ExecuteScrollIntoView(IUIAutomationElement element)
    {
        IUIAutomationScrollItemPattern? pattern = null;
        try
        {
            if (element.GetCurrentPattern(UIA_PATTERN_ID.UIA_ScrollItemPatternId) is not IUIAutomationScrollItemPattern p)
            {
                return new PatternExecutionOutcome(false, false, ErrorCode.ERR_PATTERN_UNAVAILABLE, "控件不支持 ScrollItemPattern。");
            }

            pattern = p;
            pattern.ScrollIntoView();
            return new PatternExecutionOutcome(true, true, ErrorCode.None, "ScrollItemPattern.ScrollIntoView() 已调用。");
        }
        finally
        {
            UiaInteropHelpers.ReleaseComReference(pattern);
        }
    }
}
