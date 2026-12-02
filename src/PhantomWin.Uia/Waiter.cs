using System.Diagnostics;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;

namespace PhantomWin.Uia;

/// <summary>
/// UIA 异步等待条件轮询器：以约 50ms 步长评估
/// <see cref="WaitConditionKind"/>（ElementExists / ElementGone / PropertyEquals / TextContains / WindowClosed）。
/// </summary>
public sealed class Waiter
{
    public const int DefaultPollIntervalMs = 50;

    private readonly IUiaTargetExecutor _targetExecutor;
    private readonly TreeReader _treeReader;
    private readonly SnapshotStore _snapshotStore;

    internal Action<string, int>? BeforeElementEvaluateForTest { get; set; }

    public Waiter(UiaThread uiaThread, TreeReader treeReader, SnapshotStore snapshotStore)
        : this(
            (IUiaTargetExecutor)(uiaThread ?? throw new ArgumentNullException(nameof(uiaThread))),
            treeReader,
            snapshotStore)
    {
    }

    internal Waiter(
        IUiaTargetExecutor targetExecutor,
        TreeReader treeReader,
        SnapshotStore snapshotStore)
    {
        _targetExecutor = targetExecutor ?? throw new ArgumentNullException(nameof(targetExecutor));
        _treeReader = treeReader ?? throw new ArgumentNullException(nameof(treeReader));
        _snapshotStore = snapshotStore ?? throw new ArgumentNullException(nameof(snapshotStore));
    }

    public async Task<WaitForResult> WaitForAsync(
        WindowIdentity target,
        WindowRef windowRef,
        int workerEpoch,
        WaitConditionKind condition,
        string? queryOrProperty,
        string? expectedValue,
        int timeoutMs,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (condition == WaitConditionKind.TextContains &&
            string.IsNullOrEmpty(expectedValue) &&
            string.IsNullOrEmpty(queryOrProperty))
        {
            throw new UiaOperationException(
                ErrorCode.ERR_INVALID_ARGUMENT,
                "WaitConditionKind.TextContains 必须指定 QueryOrProperty 或 ExpectedValue。",
                dispatched: false);
        }

        if (condition == WaitConditionKind.PropertyEquals && string.IsNullOrWhiteSpace(queryOrProperty))
        {
            throw new UiaOperationException(
                ErrorCode.ERR_INVALID_ARGUMENT,
                "WaitConditionKind.PropertyEquals 必须指定属性名称（QueryOrProperty）。",
                dispatched: false);
        }

        int effectiveTimeoutMs = Math.Max(0, timeoutMs);
        var sw = Stopwatch.StartNew();
        string? lastDetail = null;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            PollEvaluation eval = await EvaluateOnceAsync(
                target,
                windowRef,
                workerEpoch,
                condition,
                queryOrProperty,
                expectedValue,
                ct).ConfigureAwait(false);

            lastDetail = eval.Detail;
            if (eval.Matched)
            {
                string? snapshotId = eval.SnapshotId;
                if (eval.ShouldPersistFinalSnapshot && UiaInteropHelpers.IsTargetWindowAlive(target))
                {
                    snapshotId = await CaptureSnapshotIdBestEffortAsync(target, windowRef, workerEpoch, ct).ConfigureAwait(false);
                }

                return new WaitForResult(true, sw.Elapsed.TotalMilliseconds, snapshotId, eval.Detail);
            }

            long remainingMs = effectiveTimeoutMs - sw.ElapsedMilliseconds;
            if (remainingMs <= 0)
            {
                return new WaitForResult(false, sw.Elapsed.TotalMilliseconds, null, lastDetail ?? "等待条件超时未满足。");
            }

            int delayMs = (int)Math.Min(DefaultPollIntervalMs, remainingMs);
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<PollEvaluation> EvaluateOnceAsync(
        WindowIdentity target,
        WindowRef windowRef,
        int workerEpoch,
        WaitConditionKind condition,
        string? queryOrProperty,
        string? expectedValue,
        CancellationToken ct)
    {
        if (condition == WaitConditionKind.WindowClosed)
        {
            bool alive = UiaInteropHelpers.IsTargetWindowAlive(target);
            if (!alive)
            {
                _snapshotStore.InvalidateWindow(target);
                return new PollEvaluation(true, null, false, "窗口已关闭或句柄已失效。");
            }

            return new PollEvaluation(false, null, false, "窗口仍处于打开状态。");
        }

        if (!UiaInteropHelpers.IsTargetWindowAlive(target))
        {
            if (condition == WaitConditionKind.ElementGone)
            {
                _snapshotStore.InvalidateWindow(target);
                return new PollEvaluation(true, null, false, "目标窗口已关闭，元素已消失。");
            }

            return new PollEvaluation(false, null, false, "目标窗口已关闭。");
        }

        return await _targetExecutor.InvokeTargetAsync(target, (uia, res, bypassEventCache) =>
        {
            try
            {
                return condition switch
                {
                    WaitConditionKind.ElementExists => EvaluateElementExists(uia, res, target, windowRef, workerEpoch, queryOrProperty, bypassEventCache, ct),
                    WaitConditionKind.ElementGone => EvaluateElementGone(uia, res, target, windowRef, workerEpoch, queryOrProperty, bypassEventCache, ct),
                    WaitConditionKind.TextContains => EvaluateTextContains(uia, res, target, windowRef, workerEpoch, queryOrProperty, expectedValue, bypassEventCache, ct),
                    WaitConditionKind.PropertyEquals => EvaluatePropertyEquals(uia, res, target, windowRef, workerEpoch, queryOrProperty!, expectedValue, bypassEventCache, ct),
                    _ => new PollEvaluation(false, null, false, $"未支持的等待条件: {condition}")
                };
            }
            catch (UiaOperationException ex) when (ex.ErrorCode == ErrorCode.ERR_STALE_WINDOW && condition == WaitConditionKind.ElementGone)
            {
                return new PollEvaluation(true, null, false, "目标窗口已关闭，元素已消失。");
            }
            catch (UiaOperationException ex)
            {
                return new PollEvaluation(false, null, false, ex.Message);
            }
        }, ct).ConfigureAwait(false);
    }

    private PollEvaluation EvaluateElementExists(
        IUIAutomation2 uia,
        UiaCachedResources sharedResources,
        WindowIdentity target,
        WindowRef windowRef,
        int workerEpoch,
        string? query,
        bool bypassEventCache,
        CancellationToken ct)
    {
        TreeReadOutcome outcome = _treeReader.ReadTree(
            uia,
            target,
            windowRef,
            workerEpoch,
            query,
            scopeElement: null,
            sinceSnapshotId: null,
            maxNodes: TreeReader.DefaultMaxNodes,
            maxDepth: TreeReader.DefaultMaxDepth,
            persistSnapshot: false,
            sharedResources: sharedResources,
            ct: ct,
            bypassEventCache: bypassEventCache);

        if (outcome.Summary.Elements.Count > 0)
        {
            ObservedElement first = outcome.Summary.Elements[0];
            return new PollEvaluation(
                true,
                null,
                true,
                $"匹配到元素 {first.Fingerprint.ControlType}:{first.Fingerprint.Name} (共 {outcome.Summary.Elements.Count} 个)");
        }

        return new PollEvaluation(false, null, false, $"未找到匹配 '{query}' 的元素。");
    }

    private PollEvaluation EvaluateElementGone(
        IUIAutomation2 uia,
        UiaCachedResources sharedResources,
        WindowIdentity target,
        WindowRef windowRef,
        int workerEpoch,
        string? query,
        bool bypassEventCache,
        CancellationToken ct)
    {
        TreeReadOutcome outcome = _treeReader.ReadTree(
            uia,
            target,
            windowRef,
            workerEpoch,
            query,
            scopeElement: null,
            sinceSnapshotId: null,
            maxNodes: TreeReader.DefaultMaxNodes,
            maxDepth: TreeReader.DefaultMaxDepth,
            persistSnapshot: false,
            sharedResources: sharedResources,
            ct: ct,
            bypassEventCache: bypassEventCache);

        if (outcome.Summary.Elements.Count == 0)
        {
            return outcome.Summary.Truncated
                ? new PollEvaluation(false, null, false, $"窗口树已截断 (Visited={outcome.Summary.TotalVisited})，无法确认元素 '{query}' 已完全消失。")
                : new PollEvaluation(true, null, false, $"元素 '{query}' 已不存在。");
        }

        return new PollEvaluation(false, null, false, $"元素 '{query}' 仍存在 {outcome.Summary.Elements.Count} 个匹配项。");
    }

    private PollEvaluation EvaluateTextContains(
        IUIAutomation2 uia,
        UiaCachedResources sharedResources,
        WindowIdentity target,
        WindowRef windowRef,
        int workerEpoch,
        string? queryOrProperty,
        string? expectedValue,
        bool bypassEventCache,
        CancellationToken ct)
    {
        string needle = !string.IsNullOrEmpty(expectedValue) ? expectedValue : queryOrProperty!;
        bool hasElementFilter = !string.IsNullOrWhiteSpace(queryOrProperty) &&
                                !string.Equals(queryOrProperty, needle, StringComparison.Ordinal);

        TreeReadOutcome outcome = _treeReader.ReadTree(
            uia,
            target,
            windowRef,
            workerEpoch,
            query: hasElementFilter ? queryOrProperty : null,
            scopeElement: null,
            sinceSnapshotId: null,
            maxNodes: 300,
            maxDepth: TreeReader.DefaultMaxDepth,
            persistSnapshot: false,
            sharedResources: sharedResources,
            updateEventCacheWhenUnpersisted: !hasElementFilter,
            ct: ct,
            bypassEventCache: bypassEventCache);

        int elementIndex = 0;
        foreach (ObservedElement el in outcome.Summary.Elements)
        {
            BeforeElementEvaluateForTest?.Invoke("TextContains", elementIndex++);
            ct.ThrowIfCancellationRequested();
            if (el.IsPassword)
            {
                continue;
            }

            if (el.Fingerprint.Name.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(el.SafeValuePreview) &&
                 el.SafeValuePreview.Contains(needle, StringComparison.OrdinalIgnoreCase)))
            {
                string? persistedId = TryPersistOutcomeDirectly(target, outcome, isFilteredQuery: hasElementFilter);
                return new PollEvaluation(
                    true,
                    persistedId,
                    ShouldPersistFinalSnapshot: persistedId is null,
                    $"在 {el.Fingerprint.ControlType}('{el.Fingerprint.AutomationId}') 中命中文本 '{needle}'。");
            }
        }

        return new PollEvaluation(false, null, false, $"尚未在窗口树中找到包含 '{needle}' 的非密码文本。");
    }

    private PollEvaluation EvaluatePropertyEquals(
        IUIAutomation2 uia,
        UiaCachedResources sharedResources,
        WindowIdentity target,
        WindowRef windowRef,
        int workerEpoch,
        string queryOrProperty,
        string? expectedValue,
        bool bypassEventCache,
        CancellationToken ct)
    {
        (string? elementQuery, string propertyName) = ParsePropertySpec(queryOrProperty);
        TreeReadOutcome outcome = _treeReader.ReadTree(
            uia,
            target,
            windowRef,
            workerEpoch,
            query: elementQuery,
            scopeElement: null,
            sinceSnapshotId: null,
            maxNodes: 300,
            maxDepth: TreeReader.DefaultMaxDepth,
            persistSnapshot: false,
            sharedResources: sharedResources,
            updateEventCacheWhenUnpersisted: string.IsNullOrWhiteSpace(elementQuery),
            ct: ct,
            bypassEventCache: bypassEventCache);

        long rootHwnd = UiaInteropHelpers.ResolveEffectiveHwnd(target);
        IUIAutomationElement? root = null;
        try
        {
            root = uia.ElementFromHandle(new HWND((nint)rootHwnd));

            int elementIndex = 0;
            foreach (ObservedElement el in outcome.Summary.Elements)
            {
                BeforeElementEvaluateForTest?.Invoke("PropertyEquals", elementIndex++);
                ct.ThrowIfCancellationRequested();
                string? actual = ReadElementPropertyString(uia, root, el, propertyName);
                if (actual is not null &&
                    string.Equals(actual, expectedValue ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                {
                    string? persistedId = TryPersistOutcomeDirectly(target, outcome, isFilteredQuery: !string.IsNullOrWhiteSpace(elementQuery));
                    return new PollEvaluation(
                        true,
                        persistedId,
                        ShouldPersistFinalSnapshot: persistedId is null,
                        $"元素 {el.Fingerprint.ControlType} 属性 {propertyName} 已满足期望条件 (len={actual.Length})。");
                }
            }

            return new PollEvaluation(
                false,
                null,
                false,
                $"属性 {propertyName} 尚未满足期望条件 (expectedLen={expectedValue?.Length ?? 0})。");
        }
        finally
        {
            UiaInteropHelpers.ReleaseComReference(root);
        }
    }

    private static (string? ElementQuery, string PropertyName) ParsePropertySpec(string spec)
    {
        int sep = spec.LastIndexOf('.');
        if (sep <= 0)
        {
            sep = spec.LastIndexOf(':');
        }

        if (sep > 0 && sep < spec.Length - 1)
        {
            return (spec[..sep].Trim(), spec[(sep + 1)..].Trim());
        }

        return (null, spec.Trim());
    }

    private static string? ReadElementPropertyString(
        IUIAutomation2 uia,
        IUIAutomationElement? root,
        ObservedElement el,
        string propertyName)
    {
        if (propertyName.Equals("Name", StringComparison.OrdinalIgnoreCase))
        {
            return el.Fingerprint.Name;
        }

        if (propertyName.Equals("AutomationId", StringComparison.OrdinalIgnoreCase))
        {
            return el.Fingerprint.AutomationId;
        }

        if (propertyName.Equals("ControlType", StringComparison.OrdinalIgnoreCase))
        {
            return el.Fingerprint.ControlType;
        }

        if (propertyName.Equals("IsEnabled", StringComparison.OrdinalIgnoreCase))
        {
            return el.IsEnabled ? "true" : "false";
        }

        if (propertyName.Equals("IsOffscreen", StringComparison.OrdinalIgnoreCase))
        {
            return el.IsOffscreen ? "true" : "false";
        }

        if (propertyName.Equals("IsPassword", StringComparison.OrdinalIgnoreCase))
        {
            return el.IsPassword ? "true" : "false";
        }

        if (propertyName.Equals("SafeValuePreview", StringComparison.OrdinalIgnoreCase))
        {
            return el.IsPassword ? null : (el.SafeValuePreview ?? string.Empty);
        }

        if (root is null || el.Fingerprint.RuntimeId.Length == 0 || el.IsPassword)
        {
            return null;
        }

        IUIAutomationCondition? cond = null;
        IUIAutomationElement? live = null;
        IUIAutomationTogglePattern? toggle = null;
        IUIAutomationSelectionItemPattern? sel = null;
        IUIAutomationExpandCollapsePattern? exp = null;
        IUIAutomationValuePattern? valPat = null;
        try
        {
            cond = uia.CreatePropertyCondition(
                UIA_PROPERTY_ID.UIA_RuntimeIdPropertyId,
                el.Fingerprint.RuntimeId);
            live = root.FindFirst(TreeScope.TreeScope_Subtree, cond);
            if (live is null || live.CurrentIsPassword)
            {
                return null;
            }

            if (propertyName.Equals("ToggleState", StringComparison.OrdinalIgnoreCase) &&
                live.GetCurrentPattern(UIA_PATTERN_ID.UIA_TogglePatternId) is IUIAutomationTogglePattern t)
            {
                toggle = t;
                return toggle.CurrentToggleState switch
                {
                    ToggleState.ToggleState_On => "On",
                    ToggleState.ToggleState_Off => "Off",
                    ToggleState.ToggleState_Indeterminate => "Indeterminate",
                    _ => toggle.CurrentToggleState.ToString()
                };
            }

            if (propertyName.Equals("IsSelected", StringComparison.OrdinalIgnoreCase) &&
                live.GetCurrentPattern(UIA_PATTERN_ID.UIA_SelectionItemPatternId) is IUIAutomationSelectionItemPattern s)
            {
                sel = s;
                return sel.CurrentIsSelected ? "true" : "false";
            }

            if (propertyName.Equals("ExpandCollapseState", StringComparison.OrdinalIgnoreCase) &&
                live.GetCurrentPattern(UIA_PATTERN_ID.UIA_ExpandCollapsePatternId) is IUIAutomationExpandCollapsePattern e)
            {
                exp = e;
                return exp.CurrentExpandCollapseState switch
                {
                    ExpandCollapseState.ExpandCollapseState_Expanded => "Expanded",
                    ExpandCollapseState.ExpandCollapseState_Collapsed => "Collapsed",
                    ExpandCollapseState.ExpandCollapseState_PartiallyExpanded => "PartiallyExpanded",
                    ExpandCollapseState.ExpandCollapseState_LeafNode => "LeafNode",
                    _ => exp.CurrentExpandCollapseState.ToString()
                };
            }

            if (propertyName.Equals("Value", StringComparison.OrdinalIgnoreCase) &&
                live.GetCurrentPattern(UIA_PATTERN_ID.UIA_ValuePatternId) is IUIAutomationValuePattern vp)
            {
                valPat = vp;
                if (live.CurrentIsPassword)
                {
                    return null;
                }

                return UiaInteropHelpers.ReadAndFreeBstr(valPat.CurrentValue);
            }
        }
        catch (COMException)
        {
        }
        finally
        {
            UiaInteropHelpers.ReleaseComReference(valPat);
            UiaInteropHelpers.ReleaseComReference(exp);
            UiaInteropHelpers.ReleaseComReference(sel);
            UiaInteropHelpers.ReleaseComReference(toggle);
            UiaInteropHelpers.ReleaseComReference(live);
            UiaInteropHelpers.ReleaseCom(cond);
        }

        return null;
    }

    private string? TryPersistOutcomeDirectly(
        WindowIdentity target,
        TreeReadOutcome outcome,
        bool isFilteredQuery)
    {
        if (isFilteredQuery ||
            outcome.Summary.Truncated ||
            outcome.Summary.Elements.Count == 0 ||
            outcome.Summary.Elements.Count > TreeReader.DefaultMaxNodes ||
            outcome.Summary.Elements.Count != outcome.CapturedRecords.Count)
        {
            return null;
        }

        var pairs = new List<(ObservedElement Observed, SnapshotNodeRecord Record)>(outcome.Summary.Elements.Count);
        for (int i = 0; i < outcome.Summary.Elements.Count; i++)
        {
            pairs.Add((outcome.Summary.Elements[i], outcome.CapturedRecords[i]));
        }

        StoredSnapshot saved = _snapshotStore.SaveSnapshot(target, pairs, DateTimeOffset.UtcNow);
        return saved.SnapshotId;
    }

    private async Task<string?> CaptureSnapshotIdBestEffortAsync(
        WindowIdentity target,
        WindowRef windowRef,
        int workerEpoch,
        CancellationToken ct)
    {
        try
        {
            TreeReadOutcome saved = await _targetExecutor.InvokeTargetAsync(target, (uia, res, bypassEventCache) =>
                _treeReader.ReadTree(
                    uia,
                    target,
                    windowRef,
                    workerEpoch,
                    query: null,
                    scopeElement: null,
                    sinceSnapshotId: null,
                    maxNodes: TreeReader.DefaultMaxNodes,
                    maxDepth: TreeReader.DefaultMaxDepth,
                    persistSnapshot: true,
                    sharedResources: res,
                    ct: ct,
                    bypassEventCache: bypassEventCache), ct).ConfigureAwait(false);
            return saved.Summary.SnapshotId;
        }
        catch
        {
            return null;
        }
    }

    private readonly record struct PollEvaluation(
        bool Matched,
        string? SnapshotId,
        bool ShouldPersistFinalSnapshot,
        string Detail);
}
