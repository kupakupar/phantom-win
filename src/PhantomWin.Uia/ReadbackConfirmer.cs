using System.Diagnostics;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using Windows.Win32.UI.Accessibility;

namespace PhantomWin.Uia;

public sealed record ReadbackOutcome(
    bool Confirmed,
    ErrorCode Error,
    string Detail);

/// <summary>
/// 动作后置只读回读验证器：在专用 MTA 线程上执行短窗口微轮询（0..120ms），
/// 核验控件状态是否达到预期，失败时返回 <see cref="ErrorCode.ERR_POSTCONDITION_FAILED"/>。
/// </summary>
public sealed class ReadbackConfirmer
{
    public const int DefaultPollWindowMs = 120;
    public const int PollStepMs = 20;
    public const double ScrollTolerancePercent = 6.0;

    internal Task<ReadbackOutcome> ConfirmAsync(
        UiaThread uiaThread,
        Func<IUIAutomation2, IUIAutomationElement?> resolveElementOnSta,
        Func<IUIAutomation2, IUIAutomationElement?> resolveRootOnSta,
        ActionKind action,
        PatternExecutionOutcome execution,
        string? textValue,
        bool? desiredToggle,
        string? expectCondition,
        CancellationToken ct)
    {
        return ConfirmAsync(
            uiaThread,
            (uia, _) => (resolveElementOnSta(uia), ErrorCode.None),
            resolveRootOnSta,
            action,
            execution,
            textValue,
            desiredToggle,
            expectCondition,
            ct);
    }

    internal Task<ReadbackOutcome> ConfirmAsync(
        UiaThread uiaThread,
        Func<IUIAutomation2, UiaCachedResources, IUIAutomationElement?> resolveElementOnSta,
        Func<IUIAutomation2, IUIAutomationElement?> resolveRootOnSta,
        ActionKind action,
        PatternExecutionOutcome execution,
        string? textValue,
        bool? desiredToggle,
        string? expectCondition,
        CancellationToken ct)
    {
        return ConfirmAsync(
            uiaThread,
            (uia, res) => (resolveElementOnSta(uia, res), ErrorCode.None),
            resolveRootOnSta,
            action,
            execution,
            textValue,
            desiredToggle,
            expectCondition,
            ct);
    }

    internal Task<ReadbackOutcome> ConfirmAsync(
        UiaThread uiaThread,
        Func<IUIAutomation2, UiaCachedResources, (IUIAutomationElement? Element, ErrorCode BindError)> resolveElementOnSta,
        Func<IUIAutomation2, IUIAutomationElement?> resolveRootOnSta,
        ActionKind action,
        PatternExecutionOutcome execution,
        string? textValue,
        bool? desiredToggle,
        string? expectCondition,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(uiaThread);
        return ConfirmCoreAsync(
            (work, token) => uiaThread.InvokeAsync(work, token),
            resolveElementOnSta,
            resolveRootOnSta,
            action,
            execution,
            textValue,
            desiredToggle,
            expectCondition,
            ct);
    }

    internal Task<ReadbackOutcome> ConfirmAsync(
        IUiaTargetExecutor targetExecutor,
        WindowIdentity target,
        Func<IUIAutomation2, UiaCachedResources, (IUIAutomationElement? Element, ErrorCode BindError)> resolveElementOnSta,
        Func<IUIAutomation2, IUIAutomationElement?> resolveRootOnSta,
        ActionKind action,
        PatternExecutionOutcome execution,
        string? textValue,
        bool? desiredToggle,
        string? expectCondition,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targetExecutor);
        ArgumentNullException.ThrowIfNull(target);
        return ConfirmCoreAsync(
            (work, token) => targetExecutor.InvokeTargetAsync(target, (uia, res, _) => work(uia, res), token),
            resolveElementOnSta,
            resolveRootOnSta,
            action,
            execution,
            textValue,
            desiredToggle,
            expectCondition,
            ct);
    }

    internal Task<ReadbackOutcome> ConfirmUnboundForTestAsync(
        UiaThread uiaThread,
        long rootHwnd,
        ErrorCode bindError,
        ActionKind action,
        PatternExecutionOutcome execution,
        string? textValue,
        bool? desiredToggle,
        string? expectCondition,
        CancellationToken ct)
    {
        return ConfirmAsync(
            uiaThread,
            (_, _) => ((IUIAutomationElement?)null, bindError),
            uia => rootHwnd != 0
                ? uia.ElementFromHandle(new Windows.Win32.Foundation.HWND((nint)rootHwnd))
                : null,
            action,
            execution,
            textValue,
            desiredToggle,
            expectCondition,
            ct);
    }

    private static async Task<ReadbackOutcome> ConfirmCoreAsync(
        Func<Func<IUIAutomation2, UiaCachedResources, ReadbackOutcome>, CancellationToken, Task<ReadbackOutcome>> invokeOnSta,
        Func<IUIAutomation2, UiaCachedResources, (IUIAutomationElement? Element, ErrorCode BindError)> resolveElementOnSta,
        Func<IUIAutomation2, IUIAutomationElement?> resolveRootOnSta,
        ActionKind action,
        PatternExecutionOutcome execution,
        string? textValue,
        bool? desiredToggle,
        string? expectCondition,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(resolveElementOnSta);
        ArgumentNullException.ThrowIfNull(resolveRootOnSta);
        ArgumentNullException.ThrowIfNull(execution);

        var sw = Stopwatch.StartNew();
        ReadbackOutcome latest = new(false, ErrorCode.ERR_POSTCONDITION_FAILED, "尚未执行回读校验。");

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            latest = await invokeOnSta((uia, res) =>
            {
                IUIAutomationElement? element = null;
                IUIAutomationElement? root = null;
                try
                {
                    (element, ErrorCode bindError) = resolveElementOnSta(uia, res);
                    if (element is null ||
                        (!string.IsNullOrWhiteSpace(expectCondition) && action != ActionKind.SetText))
                    {
                        root = resolveRootOnSta(uia);
                    }

                    return VerifyOnceOnSta(
                        uia,
                        element,
                        bindError,
                        root,
                        action,
                        execution,
                        textValue,
                        desiredToggle,
                        expectCondition);
                }
                finally
                {
                    UiaInteropHelpers.ReleaseComReference(element);
                    UiaInteropHelpers.ReleaseComReference(root);
                }
            }, ct).ConfigureAwait(false);

            if (latest.Confirmed || IsTerminalReadbackError(latest.Error))
            {
                return latest;
            }

            long remainingMs = DefaultPollWindowMs - sw.ElapsedMilliseconds;
            if (remainingMs <= 0)
            {
                return latest;
            }

            await Task.Delay((int)Math.Min(PollStepMs, remainingMs), ct).ConfigureAwait(false);
        }
    }

    internal static ReadbackOutcome VerifyLiveElementOnSta(
        IUIAutomation2 uia,
        IUIAutomationElement refreshedElement,
        IUIAutomationElement? root,
        ActionKind action,
        PatternExecutionOutcome execution,
        string? textValue,
        bool? desiredToggle,
        string? expectCondition) =>
        VerifyOnceOnSta(
            uia,
            refreshedElement,
            ErrorCode.None,
            root,
            action,
            execution,
            textValue,
            desiredToggle,
            expectCondition);

    internal static bool IsTerminalReadbackError(ErrorCode error) =>
        error is not ErrorCode.None
            and not ErrorCode.ERR_POSTCONDITION_FAILED
            and not ErrorCode.ERR_STALE_TARGET;

    private static ReadbackOutcome VerifyOnceOnSta(
        IUIAutomation2 uia,
        IUIAutomationElement? element,
        ErrorCode bindError,
        IUIAutomationElement? root,
        ActionKind action,
        PatternExecutionOutcome execution,
        string? textValue,
        bool? desiredToggle,
        string? expectCondition)
    {
        if (element is null)
        {
            if (bindError is not ErrorCode.None and not ErrorCode.ERR_STALE_TARGET)
            {
                return new ReadbackOutcome(
                    false,
                    bindError,
                    $"动作后重绑定失败 ({bindError})，禁止将歧义或失效目标视为成功。");
            }

            if (action == ActionKind.Invoke &&
                string.IsNullOrWhiteSpace(expectCondition) &&
                root is not null)
            {
                return new ReadbackOutcome(true, ErrorCode.None, "Invoke 触发后目标元素已卸载或关闭容器。");
            }

            return new ReadbackOutcome(false, ErrorCode.ERR_POSTCONDITION_FAILED, "动作后无法定位目标元素进行回读校验。");
        }

        try
        {
            ReadbackOutcome outcome = action switch
            {
                ActionKind.SetText => VerifySetText(element, textValue ?? string.Empty, expectCondition),
                ActionKind.Toggle => VerifyToggle(element, execution.BeforeToggleState, desiredToggle),
                ActionKind.Select => VerifySelect(element),
                ActionKind.Expand => VerifyExpandCollapse(element, expectExpanded: true),
                ActionKind.Collapse => VerifyExpandCollapse(element, expectExpanded: false),
                ActionKind.Scroll => VerifyScroll(element, execution.TargetScrollH, execution.TargetScrollV),
                ActionKind.ScrollIntoView => VerifyScrollIntoView(element),
                ActionKind.Invoke => VerifyInvoke(element),
                _ => new ReadbackOutcome(false, ErrorCode.ERR_POSTCONDITION_FAILED, $"未知动作 {action}")
            };

            if (!outcome.Confirmed)
            {
                return outcome;
            }

            if (!string.IsNullOrWhiteSpace(expectCondition) && action != ActionKind.SetText)
            {
                bool matchedExpect = CheckExpectCondition(uia, element, root, expectCondition);
                if (!matchedExpect)
                {
                    return new ReadbackOutcome(
                        false,
                        ErrorCode.ERR_POSTCONDITION_FAILED,
                        $"后置条件 (len={expectCondition.Length}) 在窗口树中未满足。");
                }

                return new ReadbackOutcome(true, ErrorCode.None, $"{outcome.Detail}; expectConditionLen={expectCondition.Length} 已满足");
            }

            return outcome;
        }
        catch (Exception ex)
        {
            return new ReadbackOutcome(
                false,
                ErrorCode.ERR_POSTCONDITION_FAILED,
                $"回读校验异常 ({ex.GetType().Name}): {ex.Message}");
        }
    }

    private static ReadbackOutcome VerifySetText(
        IUIAutomationElement element,
        string expectedText,
        string? expectCondition)
    {
        if (element.CurrentIsPassword)
        {
            return new ReadbackOutcome(false, ErrorCode.ERR_SENSITIVE_TARGET, "拒绝回读密码控件值。");
        }

        IUIAutomationValuePattern? pattern = null;
        try
        {
            if (element.GetCurrentPattern(UIA_PATTERN_ID.UIA_ValuePatternId) is not IUIAutomationValuePattern p)
            {
                return new ReadbackOutcome(false, ErrorCode.ERR_POSTCONDITION_FAILED, "SetText 回读失败：ValuePattern 不可用。");
            }

            pattern = p;
            string actual = UiaInteropHelpers.ReadAndFreeBstr(pattern.CurrentValue);
            if (!string.Equals(actual, expectedText, StringComparison.Ordinal))
            {
                return new ReadbackOutcome(
                    false,
                    ErrorCode.ERR_POSTCONDITION_FAILED,
                    $"SetText 回读不匹配 (expectedLen={expectedText.Length}, actualLen={actual.Length})。");
            }

            if (!string.IsNullOrWhiteSpace(expectCondition) &&
                !actual.Contains(expectCondition, StringComparison.Ordinal))
            {
                return new ReadbackOutcome(
                    false,
                    ErrorCode.ERR_POSTCONDITION_FAILED,
                    $"SetText 回读结果未包含期望后置条件 (actualLen={actual.Length}, expectLen={expectCondition.Length})。");
            }

            return new ReadbackOutcome(true, ErrorCode.None, $"SetText 回读确认成功 (length={actual.Length})");
        }
        finally
        {
            UiaInteropHelpers.ReleaseComReference(pattern);
        }
    }

    private static ReadbackOutcome VerifyToggle(
        IUIAutomationElement element,
        ToggleState? before,
        bool? desiredToggle)
    {
        IUIAutomationTogglePattern? pattern = null;
        try
        {
            if (element.GetCurrentPattern(UIA_PATTERN_ID.UIA_TogglePatternId) is not IUIAutomationTogglePattern p)
            {
                return new ReadbackOutcome(false, ErrorCode.ERR_POSTCONDITION_FAILED, "Toggle 回读失败：TogglePattern 不可用。");
            }

            pattern = p;
            ToggleState after = pattern.CurrentToggleState;
            if (desiredToggle.HasValue)
            {
                ToggleState expected = desiredToggle.Value ? ToggleState.ToggleState_On : ToggleState.ToggleState_Off;
                return after == expected
                    ? new ReadbackOutcome(true, ErrorCode.None, $"ToggleState={after}")
                    : new ReadbackOutcome(false, ErrorCode.ERR_POSTCONDITION_FAILED, $"Toggle 状态不符：期望 {expected}，实际 {after}。");
            }

            if (before.HasValue && after == before.Value)
            {
                return new ReadbackOutcome(false, ErrorCode.ERR_POSTCONDITION_FAILED, $"Toggle 状态未发生变化（仍为 {after}）。");
            }

            return new ReadbackOutcome(true, ErrorCode.None, $"ToggleState={before} -> {after}");
        }
        finally
        {
            UiaInteropHelpers.ReleaseComReference(pattern);
        }
    }

    private static ReadbackOutcome VerifySelect(IUIAutomationElement element)
    {
        IUIAutomationSelectionItemPattern? pattern = null;
        try
        {
            if (element.GetCurrentPattern(UIA_PATTERN_ID.UIA_SelectionItemPatternId) is not IUIAutomationSelectionItemPattern p)
            {
                return new ReadbackOutcome(false, ErrorCode.ERR_POSTCONDITION_FAILED, "Select 回读失败：SelectionItemPattern 不可用。");
            }

            pattern = p;
            bool selected = pattern.CurrentIsSelected;
            return selected
                ? new ReadbackOutcome(true, ErrorCode.None, "IsSelected=True")
                : new ReadbackOutcome(false, ErrorCode.ERR_POSTCONDITION_FAILED, "Select 后 IsSelected 仍为 False。");
        }
        finally
        {
            UiaInteropHelpers.ReleaseComReference(pattern);
        }
    }

    private static ReadbackOutcome VerifyExpandCollapse(IUIAutomationElement element, bool expectExpanded)
    {
        IUIAutomationExpandCollapsePattern? pattern = null;
        try
        {
            if (element.GetCurrentPattern(UIA_PATTERN_ID.UIA_ExpandCollapsePatternId) is not IUIAutomationExpandCollapsePattern p)
            {
                return new ReadbackOutcome(false, ErrorCode.ERR_POSTCONDITION_FAILED, "Expand/Collapse 回读失败：ExpandCollapsePattern 不可用。");
            }

            pattern = p;
            ExpandCollapseState state = pattern.CurrentExpandCollapseState;
            bool ok = expectExpanded
                ? state is ExpandCollapseState.ExpandCollapseState_Expanded or ExpandCollapseState.ExpandCollapseState_PartiallyExpanded
                : state == ExpandCollapseState.ExpandCollapseState_Collapsed;

            return ok
                ? new ReadbackOutcome(true, ErrorCode.None, $"ExpandCollapseState={state}")
                : new ReadbackOutcome(false, ErrorCode.ERR_POSTCONDITION_FAILED, $"ExpandCollapseState={state} 未达到预期。");
        }
        finally
        {
            UiaInteropHelpers.ReleaseComReference(pattern);
        }
    }

    private static ReadbackOutcome VerifyScroll(IUIAutomationElement element, double? targetH, double? targetV)
    {
        IUIAutomationScrollPattern? pattern = null;
        try
        {
            if (element.GetCurrentPattern(UIA_PATTERN_ID.UIA_ScrollPatternId) is not IUIAutomationScrollPattern p)
            {
                return new ReadbackOutcome(false, ErrorCode.ERR_POSTCONDITION_FAILED, "Scroll 回读失败：ScrollPattern 不可用。");
            }

            pattern = p;
            double actualH = pattern.CurrentHorizontalScrollPercent;
            double actualV = pattern.CurrentVerticalScrollPercent;

            if (targetH.HasValue && Math.Abs(actualH - targetH.Value) > ScrollTolerancePercent)
            {
                return new ReadbackOutcome(
                    false,
                    ErrorCode.ERR_POSTCONDITION_FAILED,
                    $"水平滚动百分比偏差过大：期望 {targetH.Value:F1}%，实际 {actualH:F1}%。");
            }

            if (targetV.HasValue && Math.Abs(actualV - targetV.Value) > ScrollTolerancePercent)
            {
                return new ReadbackOutcome(
                    false,
                    ErrorCode.ERR_POSTCONDITION_FAILED,
                    $"垂直滚动百分比偏差过大：期望 {targetV.Value:F1}%，实际 {actualV:F1}%。");
            }

            return new ReadbackOutcome(true, ErrorCode.None, $"ScrollPercent=(H:{actualH:F1}%, V:{actualV:F1}%)");
        }
        finally
        {
            UiaInteropHelpers.ReleaseComReference(pattern);
        }
    }

    private static ReadbackOutcome VerifyScrollIntoView(IUIAutomationElement element)
    {
        _ = element.CurrentIsEnabled;
        bool offscreen = element.CurrentIsOffscreen;
        return new ReadbackOutcome(true, ErrorCode.None, $"ScrollIntoView 已响应 (IsOffscreen={offscreen})");
    }

    private static ReadbackOutcome VerifyInvoke(IUIAutomationElement element)
    {
        bool enabled = element.CurrentIsEnabled;
        string name = UiaInteropHelpers.ReadAndFreeBstr(element.CurrentName);
        return new ReadbackOutcome(true, ErrorCode.None, $"Invoke 已响应 (NameLen={name.Length}, IsEnabled={enabled})");
    }

    private static bool CheckExpectCondition(
        IUIAutomation2 uia,
        IUIAutomationElement element,
        IUIAutomationElement? root,
        string expectCondition)
    {
        if (ElementMatchesExpectText(element, expectCondition))
        {
            return true;
        }

        if (root is null)
        {
            return false;
        }

        IUIAutomationCondition? trueCond = null;
        IUIAutomationElementArray? arr = null;
        var elementsToRelease = new List<object>();
        try
        {
            trueCond = uia.CreateTrueCondition();
            arr = root.FindAll(TreeScope.TreeScope_Descendants, trueCond);
            if (arr is null)
            {
                return false;
            }

            int count = Math.Min(arr.Length, 400);
            for (int i = 0; i < count; i++)
            {
                try
                {
                    IUIAutomationElement child = arr.GetElement(i);
                    if (child is null)
                    {
                        continue;
                    }

                    elementsToRelease.Add(child);
                    if (ElementMatchesExpectText(child, expectCondition))
                    {
                        return true;
                    }
                }
                catch (COMException)
                {
                }
            }

            return false;
        }
        finally
        {
            UiaInteropHelpers.ReleaseAllComReferences(elementsToRelease);
            UiaInteropHelpers.ReleaseCom(arr);
            UiaInteropHelpers.ReleaseCom(trueCond);
        }
    }

    private static bool ElementMatchesExpectText(IUIAutomationElement element, string needle)
    {
        if (element.CurrentIsPassword)
        {
            return false;
        }

        string name = UiaInteropHelpers.ReadAndFreeBstr(element.CurrentName);
        if (name.Contains(needle, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        IUIAutomationValuePattern? valuePattern = null;
        try
        {
            if (UiaInteropHelpers.TryGetCurrentBool(element, UIA_PROPERTY_ID.UIA_IsValuePatternAvailablePropertyId) &&
                element.GetCurrentPattern(UIA_PATTERN_ID.UIA_ValuePatternId) is IUIAutomationValuePattern vp)
            {
                valuePattern = vp;
                if (element.CurrentIsPassword)
                {
                    return false;
                }

                string val = UiaInteropHelpers.ReadAndFreeBstr(valuePattern.CurrentValue);
                if (val.Contains(needle, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        finally
        {
            UiaInteropHelpers.ReleaseComReference(valuePattern);
        }

        return false;
    }
}
