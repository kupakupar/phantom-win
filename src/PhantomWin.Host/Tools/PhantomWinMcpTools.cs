using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Geometry;
using PhantomWin.Core.Identity;
using PhantomWin.Guard;
using PhantomWin.Host.Audit;
using PhantomWin.Host.Ledger;
using PhantomWin.Host.Registry;
using PhantomWin.Host.Supervision;
using PhantomWin.Policy;

namespace PhantomWin.Host.Tools;

/// <summary>
/// PhantomWin 九项核心 MCP 工具门面（按职责拆分为 Observe / Act / ActFinalize / ManagedBrowser / WaitFor / LaunchApp / Flow 局部文件）：
/// list_windows、inspect_window_profile、observe、act、wait_for、operation_status、launch_managed、launch_app、run_flow。
/// 所有窗口内容视作不可信数据；所有高危操作、灵敏目标、焦点入侵均在 Host 安全边界内裁决。
/// </summary>
[McpServerToolType]
public sealed partial class PhantomWinMcpTools
{
    public const int DefaultObserveMaxNodes = 150;
    public const int DefaultObserveMaxDepth = 12;
    public const int MaxAllowedObserveNodes = 500;
    public const int MaxAllowedObserveDepth = 32;
    public const int DefaultActTimeoutMs = 5000;
    public const int DefaultVisionObserveTimeoutMs = 8000;
    public const int DefaultWaitTimeoutMs = 3000;
    public const int ImmediateGuardTailMs = 100;
    public const int PermissiveGuardTailMs = 15;
    public const int BackgroundGuardTailMs = 2000;

    private readonly WorkerSupervisor _supervisor;
    private readonly WindowRegistry _registry;
    private readonly PolicyEngine _policy;
    private readonly ConfirmTokenStore _confirmTokens;
    private readonly AdmissionTable _admissions;
    private readonly CircuitBreaker _circuitBreaker;
    private readonly GuardMonitor _guardMonitor;
    private readonly ObservedSnapshotCache _snapshotCache;
    private readonly ObservedFrameCache _frameCache;
    private readonly ManagedBrowserRegistry _managedBrowserRegistry;
    private readonly ManagedBrowserSupervisor _browserSupervisor;
    private readonly OperationLedger _ledger;
    private readonly AuditLogger _auditLogger;
    private readonly SemaphoreSlim _actExecutionGate = new(1, 1);

    private static long _operationSequence;

    public PhantomWinMcpTools(
        WorkerSupervisor supervisor,
        WindowRegistry registry,
        PolicyEngine policy,
        ConfirmTokenStore confirmTokens,
        AdmissionTable admissions,
        CircuitBreaker circuitBreaker,
        GuardMonitor guardMonitor,
        ObservedSnapshotCache snapshotCache,
        OperationLedger ledger,
        AuditLogger auditLogger,
        ObservedFrameCache? frameCache = null,
        ManagedBrowserRegistry? managedBrowserRegistry = null,
        ManagedBrowserSupervisor? browserSupervisor = null)
    {
        _supervisor = supervisor ?? throw new ArgumentNullException(nameof(supervisor));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _confirmTokens = confirmTokens ?? throw new ArgumentNullException(nameof(confirmTokens));
        _admissions = admissions ?? throw new ArgumentNullException(nameof(admissions));
        _circuitBreaker = circuitBreaker ?? throw new ArgumentNullException(nameof(circuitBreaker));
        _guardMonitor = guardMonitor ?? throw new ArgumentNullException(nameof(guardMonitor));
        _snapshotCache = snapshotCache ?? throw new ArgumentNullException(nameof(snapshotCache));
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _auditLogger = auditLogger ?? throw new ArgumentNullException(nameof(auditLogger));
        _frameCache = frameCache ?? new ObservedFrameCache();
        _managedBrowserRegistry = managedBrowserRegistry ?? new ManagedBrowserRegistry();
        _browserSupervisor = browserSupervisor ?? new ManagedBrowserSupervisor(_managedBrowserRegistry, _supervisor.WorkerExecutablePath);
    }

    [McpServerTool(Name = "list_windows", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("列出当前交互会话与桌面中可见或受托管的窗口摘要（默认仅返回已授权窗口，未授权窗口隐藏标题；支持 includeProfile 一次性内联框架与权限摘要）。")]
    public CallToolResult ListWindows(
        [Description("按进程名或已授权窗口标题进行不区分大小写的子串过滤（可选）。")] string? filter = null,
        [Description("是否包含策略未授权窗口（默认 false；设为 true 时标题仍强制脱敏为 null）。")] bool includeUnauthorized = false,
        [Description("是否在已授权窗口中内联返回框架、授权作用域及策略能力摘要，减少额外 inspect_window_profile 调用（默认 false）。")] bool includeProfile = false)
    {
        var sw = Stopwatch.StartNew();
        IReadOnlyList<WindowSummary> windows = _registry.ListWindows(filter, includeUnauthorized, _policy, includeProfile, _admissions);
        sw.Stop();

        _auditLogger.Log(
            toolName: "list_windows",
            operationId: null,
            windowRef: null,
            action: null,
            elementRef: null,
            rawValue: SanitizeNonPasswordAuditParam(filter),
            isSensitivePassword: false,
            status: nameof(OperationStatus.Ok),
            reason: nameof(ErrorCode.None),
            durationMs: sw.Elapsed.TotalMilliseconds,
            detail: $"count={windows.Count};includeProfile={includeProfile}");

        return CompactFormatter.ToToolResult(new ListWindowsResponse(windows));
    }

    [McpServerTool(Name = "inspect_window_profile", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("返回指定窗口的详细安全画像：框架类型、DPI、视觉状态、授权作用域、静态已准入动作与动态学习黑名单。")]
    public CallToolResult InspectWindowProfile(
        [Description("目标窗口的不透明引用标识（来自 list_windows 的 windowRef）。")] string windowRef)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(windowRef))
        {
            sw.Stop();
            return CompactFormatter.ToToolResult(new ErrorProfileResponse(
                Status: OperationStatus.Rejected,
                Reason: ErrorCode.ERR_INVALID_ARGUMENT,
                WindowRef: windowRef,
                Message: "windowRef 不能为空。"));
        }

        var wref = new WindowRef(windowRef.Trim());
        if (!_registry.TryResolve(wref, out _, out ErrorCode resolveError))
        {
            sw.Stop();
            _auditLogger.Log("inspect_window_profile", null, wref.Value, null, null, null, false,
                nameof(OperationStatus.Rejected), resolveError.ToString(), sw.Elapsed.TotalMilliseconds);
            return CompactFormatter.ToToolResult(new ErrorProfileResponse(
                Status: OperationStatus.Rejected,
                Reason: resolveError,
                WindowRef: wref.Value,
                Message: "目标窗口不存在或句柄已失效。"));
        }

        WindowProfile? profile = _registry.InspectProfile(wref, _policy, _admissions);
        sw.Stop();
        if (profile is null)
        {
            _auditLogger.Log("inspect_window_profile", null, wref.Value, null, null, null, false,
                nameof(OperationStatus.Rejected), nameof(ErrorCode.ERR_STALE_WINDOW), sw.Elapsed.TotalMilliseconds);
            return CompactFormatter.ToToolResult(new ErrorProfileResponse(
                Status: OperationStatus.Rejected,
                Reason: ErrorCode.ERR_STALE_WINDOW,
                WindowRef: wref.Value,
                Message: "读取窗口画像时窗口已失效或被系统回收。"));
        }

        _auditLogger.Log("inspect_window_profile", null, wref.Value, null, null, null, false,
            nameof(OperationStatus.Ok), nameof(ErrorCode.None), sw.Elapsed.TotalMilliseconds,
            detail: $"scope={profile.AuthorizedScope};framework={profile.Framework}");

        bool isDenied = profile.AuthorizedScope == AuthorizationScope.Denied;
        var redacted = new RedactedWindowProfileResponse(
            WindowRef: profile.WindowRef,
            ExeName: profile.ExeName,
            ExePath: isDenied ? string.Empty : profile.ExePath,
            ExeVersion: isDenied ? null : profile.ExeVersion,
            Title: isDenied ? string.Empty : profile.Title,
            ClassName: isDenied ? string.Empty : profile.ClassName,
            Framework: profile.Framework,
            MonitorDpi: profile.MonitorDpi,
            Awareness: profile.Awareness,
            State: profile.State,
            CaptureProtected: profile.CaptureProtected,
            AuthorizedScope: profile.AuthorizedScope,
            AllowCapture: !isDenied && profile.AllowCapture,
            AllowUnverified: !isDenied && profile.AllowUnverified,
            AdmittedActions: isDenied ? [] : profile.AdmittedActions,
            LearnedUnsafe: isDenied ? [] : profile.LearnedUnsafe,
            IsManagedBrowser: !isDenied && profile.IsManagedBrowser,
            AllowBackgroundClick: !isDenied && profile.AllowBackgroundClick);

        return CompactFormatter.ToToolResult(redacted);
    }

    [McpServerTool(Name = "operation_status", ReadOnly = true, Idempotent = true, UseStructuredContent = true)]
    [Description("按 operationId 查询操作账本状态、是否已派发、确认结果、后台 2s 尾窗迟到 Guard 事件以及全局只读冻结标记。")]
    public CallToolResult OperationStatusTool(
        [Description("操作唯一 ID（由 observe / act / wait_for 返回）。")] string operationId)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(operationId))
        {
            sw.Stop();
            return CompactFormatter.ToToolResult(new OperationStatusMissingResponse(
                Found: false,
                OperationId: string.Empty,
                Reason: ErrorCode.ERR_INVALID_ARGUMENT,
                GlobalFrozen: _circuitBreaker.IsGlobalFrozen,
                Message: "operationId 不能为空。"));
        }

        bool found = _ledger.TryGet(operationId, out OperationLedgerEntry? entry);
        bool globalFrozen = _circuitBreaker.IsGlobalFrozen;
        sw.Stop();

        if (!found || entry is null)
        {
            _auditLogger.Log("operation_status", operationId, null, null, null, null, false,
                nameof(OperationStatus.Rejected), nameof(ErrorCode.ERR_INVALID_ARGUMENT), sw.Elapsed.TotalMilliseconds, "not_found");

            return CompactFormatter.ToToolResult(new OperationStatusMissingResponse(
                Found: false,
                OperationId: operationId.Trim(),
                Reason: ErrorCode.ERR_INVALID_ARGUMENT,
                GlobalFrozen: globalFrozen,
                Message: $"未在账本中找到操作 '{operationId}'。"));
        }

        OperationLedgerEntry current = SanitizeLedgerEntryForMcp(entry with { GlobalFrozen = globalFrozen });
        _auditLogger.Log("operation_status", current.OperationId, current.Envelope.WindowRef?.Value, null, null, null, false,
            nameof(OperationStatus.Ok), nameof(ErrorCode.None), sw.Elapsed.TotalMilliseconds,
            $"state={current.State};lateEvents={current.LateGuardEvents.Count}");

        return CompactFormatter.ToToolResult(current);
    }

    private void StartBackgroundTailObservation(
        string opId,
        IDisposable observationScope,
        WindowRef windowRef,
        WindowIdentity targetIdentity,
        IReadOnlySet<long> preExistingProcessHwnds,
        AdmissionKey admissionKey,
        HashSet<long> immediateSeenSequences,
        bool immediateAlreadyRecordedIntrusion)
    {
        _guardMonitor.MarkEnteredTailWindow(opId);
        _ = Task.Run(async () =>
        {
            try
            {
                IReadOnlyList<GuardEventRecord> tailEvents =
                    await _guardMonitor.CompleteObservationAsync(opId, BackgroundGuardTailMs, CancellationToken.None).ConfigureAwait(false);

                List<GuardEventRecord> unseenTailEvents = [];
                foreach (GuardEventRecord ev in tailEvents)
                {
                    if (!immediateSeenSequences.Contains(ev.Sequence))
                    {
                        unseenTailEvents.Add(ev);
                    }
                }

                GuardClassification tailClass = GuardEventClassifier.ClassifyGuardEvents(unseenTailEvents, targetIdentity, preExistingProcessHwnds);
                IReadOnlyList<GuardEventRecord> newViolations = tailClass.RealViolations;
                List<GuardEventRecord> newAppSpawnedTagged = GuardEventClassifier.TagAppSpawnedEvents(tailClass.AppSpawnedEvents);
                var newSuspectCombined = new List<GuardEventRecord>(tailClass.Suspects.Count + newAppSpawnedTagged.Count);
                newSuspectCombined.AddRange(tailClass.Suspects);
                newSuspectCombined.AddRange(newAppSpawnedTagged);

                if (newViolations.Count > 0 && !immediateAlreadyRecordedIntrusion && !_policy.IsGuardFreezeDisabled)
                {
                    string reason = $"Delayed guard intrusion during {BackgroundGuardTailMs}ms tail window: {GuardEventClassifier.FormatGuardSummary(newViolations)}";
                    _circuitBreaker.RecordIntrusion(windowRef, admissionKey, reason);
                }

                GuardEventRecord[] lateToAppend = GuardEventClassifier.CombineSortedEvents(newViolations, newSuspectCombined);
                _ledger.AppendLateGuardEvents(opId, lateToAppend, _circuitBreaker.IsGlobalFrozen);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
            finally
            {
                observationScope.Dispose();
            }
        });
    }

    private (CallToolResult ToolResult, ObserveToolResponse Dto) BuildObserveFailureTuple(
        string opId,
        WindowRef? wref,
        string mode,
        OperationStatus status,
        ErrorCode error,
        double durationMs,
        string detail)
    {
        _auditLogger.Log("observe", opId, wref?.Value, null, null, null, false,
            status.ToString(), error.ToString(), durationMs, detail);
        var dto = new ObserveToolResponse(
            Status: status,
            Reason: error,
            OperationId: opId,
            WindowRef: wref,
            Mode: mode,
            UntrustedBanner: CompactFormatter.UntrustedBannerText,
            Snapshot: null,
            Detail: detail);
        return (CompactFormatter.ToToolResult(dto), dto);
    }

    private CallToolResult BuildObserveFailure(
        string opId,
        WindowRef? wref,
        string mode,
        OperationStatus status,
        ErrorCode error,
        double durationMs,
        string detail) =>
        BuildObserveFailureTuple(opId, wref, mode, status, error, durationMs, detail).ToolResult;

    private (CallToolResult ToolResult, ActToolResponse Dto) BuildActRejectionTuple(
        string opId,
        WindowRef? wref,
        long generation,
        string? action,
        string? elementRef,
        string? rawValue,
        bool isSensitivePassword,
        ErrorCode error,
        double durationMs,
        string detail,
        string? confirmToken = null,
        string tier = ExecutionTiers.Tier1Uia)
    {
        var envelope = new OperationEnvelope(
            OperationStatus.Rejected,
            error,
            opId,
            wref,
            generation,
            _supervisor.CurrentEpoch);

        string safeDetail = SanitizeMcpDiagnosticText(detail);
        var dto = new ActToolResponse(
            Envelope: envelope,
            Dispatched: false,
            Confirmed: false,
            Tier: tier,
            Guard: GuardVerdict.Clean,
            Postcondition: safeDetail,
            ConfirmToken: confirmToken,
            GuardEvents: null,
            Candidates: null);

        _auditLogger.Log("act", opId, wref?.Value, action, elementRef,
            isSensitivePassword ? (rawValue ?? "[SENSITIVE]") : SanitizeNonPasswordAuditParam(rawValue),
            isSensitivePassword,
            nameof(OperationStatus.Rejected), error.ToString(), durationMs,
            isSensitivePassword ? "sensitive_target_blocked" : SanitizeAuditDetail(safeDetail));
        return (CompactFormatter.ToToolResult(dto), dto);
    }

    private CallToolResult BuildActRejection(
        string opId,
        WindowRef? wref,
        long generation,
        string? action,
        string? elementRef,
        string? rawValue,
        bool isSensitivePassword,
        ErrorCode error,
        double durationMs,
        string detail,
        string? confirmToken = null,
        string tier = ExecutionTiers.Tier1Uia) =>
        BuildActRejectionTuple(
            opId, wref, generation, action, elementRef, rawValue, isSensitivePassword,
            error, durationMs, detail, confirmToken, tier).ToolResult;

    internal static OperationLedgerEntry SanitizeLedgerEntryForMcp(OperationLedgerEntry entry)
    {
        GuardEventRecord[] sanitizedLate = entry.LateGuardEvents.Count == 0
            ? []
            : SanitizeGuardEventsForMcp([.. entry.LateGuardEvents]) ?? [];
        return entry with { LateGuardEvents = sanitizedLate };
    }

    internal static GuardEventRecord[]? SanitizeGuardEventsForMcp(GuardEventRecord[] events)
    {
        if (events.Length == 0)
        {
            return null;
        }

        var sanitized = new GuardEventRecord[events.Length];
        for (int i = 0; i < events.Length; i++)
        {
            GuardEventRecord ev = events[i];
            sanitized[i] = ev with
            {
                Hwnd = 0,
                HCursor = 0,
                Detail = ev.Detail is null ? null : SanitizeMcpDiagnosticText(ev.Detail)
            };
        }

        return sanitized;
    }

    internal static string SanitizeMcpDiagnosticText(string? detail)
    {
        if (string.IsNullOrEmpty(detail))
        {
            return string.Empty;
        }

        string text = RedactHexPointerRegex().Replace(detail, "[redacted]");
        text = RedactLoopbackUrlRegex().Replace(text, "[loopback-redacted]");
        return text;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"(?<![A-Za-z0-9_])0x[0-9A-Fa-f]{1,16}\b")]
    private static partial System.Text.RegularExpressions.Regex RedactHexPointerRegex();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?:ws|wss|http|https)://(?:127\.0\.0\.1|\[::1\]|localhost)(?::\d+)?(?:/[^\s""'<>]*)?", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex RedactLoopbackUrlRegex();

    private (CallToolResult ToolResult, WaitForToolResponse Dto) BuildWaitFailureTuple(
        string opId,
        WindowRef? wref,
        OperationStatus status,
        ErrorCode error,
        double durationMs,
        string detail)
    {
        _auditLogger.Log("wait_for", opId, wref?.Value, null, null, null, false,
            status.ToString(), error.ToString(), durationMs, SanitizeAuditDetail(detail));
        var dto = new WaitForToolResponse(
            Status: status,
            Reason: error,
            OperationId: opId,
            WindowRef: wref,
            Result: new WaitForResult(false, durationMs, null, detail));
        return (CompactFormatter.ToToolResult(dto), dto);
    }

    private void ReleaseReservedKeyIfNeeded(string? reservedKey, string opId, ref bool committedOrReleasedKey)
    {
        if (!committedOrReleasedKey && reservedKey is not null)
        {
            _ledger.ReleaseIdempotencyReservation(reservedKey, opId);
            committedOrReleasedKey = true;
        }
    }

    private void StoreIdempotentResponse(string? idempotencyKey, string opId, ActToolResponse response, string requestDigest)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return;
        }

        string serialized = CompactFormatter.Serialize(response);
        _ledger.StoreIdempotentResult(idempotencyKey, opId, serialized, requestDigest);
    }

    private static string? SanitizeNonPasswordAuditParam(string? rawValue) =>
        rawValue is null ? null : $"[omitted:len={rawValue.Length}]";

    private static string? SanitizeAuditDetail(string? detail) =>
        AuditLogger.SanitizeValuePreview(detail, isSensitivePassword: false);

    private string NextOperationId(string prefix)
    {
        long seq = Interlocked.Increment(ref _operationSequence);
        return $"{prefix}_{Environment.ProcessId}_{seq}";
    }
}
