using System.Collections.Concurrent;
using System.Diagnostics;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Adapters.Chromium.Accessibility;

/// <summary>向目标窗口发送 <c>WM_GETOBJECT</c> 的抽象接口（便于在 Wave 1 无真实窗口时进行可控单元测试）。</summary>
public interface IWindowGetObjectMessenger
{
    bool IsWindowValid(long hwnd);
    bool TrySendWmGetObject(long hwnd, int timeoutMs, out nint result);
}

/// <summary>基于 CsWin32 <c>SendMessageTimeoutW</c> 的无焦点唤醒消息发送器。</summary>
public sealed unsafe class Win32WindowGetObjectMessenger : IWindowGetObjectMessenger
{
    private const uint WmGetObjectMsg = 0x003D;
    private static readonly nint ObjidClient = unchecked((nint)(-4));

    public bool IsWindowValid(long hwnd) => hwnd != 0 && PInvoke.IsWindow(new HWND((nint)hwnd));

    public bool TrySendWmGetObject(long hwnd, int timeoutMs, out nint result)
    {
        result = 0;
        if (!IsWindowValid(hwnd))
        {
            return false;
        }

        nuint rawResult = 0;
        LRESULT sendStatus = PInvoke.SendMessageTimeout(
            new HWND((nint)hwnd),
            WmGetObjectMsg,
            default,
            new LPARAM(ObjidClient),
            SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG | SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_BLOCK,
            checked((uint)Math.Max(1, timeoutMs)),
            &rawResult);

        result = unchecked((nint)rawResult);
        return sendStatus != 0;
    }
}

/// <summary><c>WM_GETOBJECT</c> 按应用白名单探针配置（绝不作为全局默认开关）。</summary>
public sealed record WmGetObjectProbeOptions
{
    /// <summary>全局默认策略常量：必须保持 <c>false</c>，仅按应用白名单显式触发。</summary>
    public bool EnabledByDefault { get; init; } = false;

    public IReadOnlySet<string> AllowedExeNames { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public int TimeoutMs { get; init; } = 1000;
}

/// <summary>单次 <c>WM_GETOBJECT</c> 探针调用结果。</summary>
public sealed record WmGetObjectProbeResult(
    bool Triggered,
    bool Succeeded,
    string ExeName,
    double ElapsedMs,
    nint RawResult,
    ErrorCode ErrorCode,
    string? SkipReason = null);

/// <summary>按应用或全局汇总的 <c>WM_GETOBJECT</c> 唤醒性能开销指标（用于文档披露）。</summary>
public sealed record WmGetObjectMetricsSnapshot(
    long TotalAttempts,
    long TriggeredCount,
    long SuccessCount,
    long TimeoutOrFailureCount,
    double MinElapsedMs,
    double MeanElapsedMs,
    double P95ElapsedMs,
    double MaxElapsedMs,
    IReadOnlyDictionary<string, WmGetObjectAppMetrics> PerApplication);

public sealed record WmGetObjectAppMetrics(
    string ExeName,
    long TriggeredCount,
    long SuccessCount,
    long TimeoutOrFailureCount,
    double MeanElapsedMs,
    double P95ElapsedMs,
    double MaxElapsedMs);

/// <summary>非托管 Chromium/Electron 视觉帧可信度评估结论。</summary>
public sealed record ChromiumFrameTrustAssessment(
    FrameTrust FrameTrust,
    bool CanUseAsSoleVerificationBasis,
    string Rationale);

/// <summary>
/// <c>WM_GETOBJECT</c> 按应用白名单显式唤醒探针与 Chromium/Electron 帧可信度裁决器（裁决 #13）：
/// 1. 绝不作为全局默认开关，仅当白名单命中且显式触发时才下发 <c>WM_GETOBJECT</c>；
/// 2. 精确统计唤醒耗时与性能开销指标供兼容性文档披露；
/// 3. 对所有非托管 Chromium/Electron 强制标记 <see cref="FrameTrust.UntrustedOccluded"/>，绝不作为语义验证唯一依据。
/// </summary>
public sealed class WmGetObjectProbe
{
    private readonly WmGetObjectProbeOptions _options;
    private readonly IWindowGetObjectMessenger _messenger;
    private readonly Lock _statsLock = new();
    private readonly List<double> _triggeredDurations = [];
    private readonly ConcurrentDictionary<string, AppStatsBucket> _perAppStats = new(StringComparer.OrdinalIgnoreCase);

    private long _totalAttempts;
    private long _triggeredCount;
    private long _successCount;
    private long _failureCount;

    public WmGetObjectProbe(
        WmGetObjectProbeOptions? options = null,
        IWindowGetObjectMessenger? messenger = null)
    {
        _options = options ?? new WmGetObjectProbeOptions();
        if (_options.EnabledByDefault)
        {
            throw new ArgumentException("裁决 #13 禁止将 WM_GETOBJECT 作为全局默认开关（EnabledByDefault 必须为 false）。", nameof(options));
        }

        _messenger = messenger ?? new Win32WindowGetObjectMessenger();
    }

    public bool IsGlobalDefaultEnabled => false;

    public bool IsApplicationAllowlisted(string? exeName)
    {
        string normalized = NormalizeExeName(exeName);
        return !string.IsNullOrEmpty(normalized) && _options.AllowedExeNames.Contains(normalized);
    }

    /// <summary>
    /// 尝试执行 <c>WM_GETOBJECT</c> 唤醒：
    /// 仅当 <paramref name="explicitOptIn"/> 为 <c>true</c> 且 <paramref name="exeName"/> 命中白名单时才实际发送消息。
    /// </summary>
    public WmGetObjectProbeResult ProbeIfAllowlisted(long hwnd, string? exeName, bool explicitOptIn = false)
    {
        Interlocked.Increment(ref _totalAttempts);
        string normalizedExe = NormalizeExeName(exeName);

        if (!explicitOptIn)
        {
            return new WmGetObjectProbeResult(
                Triggered: false,
                Succeeded: false,
                ExeName: normalizedExe,
                ElapsedMs: 0,
                RawResult: 0,
                ErrorCode: ErrorCode.None,
                SkipReason: "GlobalDefaultDisabled");
        }

        if (!IsApplicationAllowlisted(normalizedExe))
        {
            return new WmGetObjectProbeResult(
                Triggered: false,
                Succeeded: false,
                ExeName: normalizedExe,
                ElapsedMs: 0,
                RawResult: 0,
                ErrorCode: ErrorCode.ERR_NOT_AUTHORIZED,
                SkipReason: "NotInAllowlist");
        }

        if (!_messenger.IsWindowValid(hwnd))
        {
            return new WmGetObjectProbeResult(
                Triggered: false,
                Succeeded: false,
                ExeName: normalizedExe,
                ElapsedMs: 0,
                RawResult: 0,
                ErrorCode: ErrorCode.ERR_STALE_WINDOW,
                SkipReason: "InvalidWindow");
        }

        long startTick = Stopwatch.GetTimestamp();
        bool ok = _messenger.TrySendWmGetObject(hwnd, _options.TimeoutMs, out nint rawResult);
        double elapsedMs = Stopwatch.GetElapsedTime(startTick).TotalMilliseconds;

        RecordTriggeredSample(normalizedExe, ok, elapsedMs);

        return new WmGetObjectProbeResult(
            Triggered: true,
            Succeeded: ok,
            ExeName: normalizedExe,
            ElapsedMs: elapsedMs,
            RawResult: rawResult,
            ErrorCode: ok ? ErrorCode.None : ErrorCode.ERR_TARGET_HUNG);
    }

    /// <summary>获取汇总与分应用的 <c>WM_GETOBJECT</c> 性能开销指标快照。</summary>
    public WmGetObjectMetricsSnapshot GetMetricsSnapshot()
    {
        double[] allSamples;
        lock (_statsLock)
        {
            allSamples = [.. _triggeredDurations];
        }

        (double min, double mean, double p95, double max) = ComputePercentiles(allSamples);

        var perApp = new Dictionary<string, WmGetObjectAppMetrics>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, AppStatsBucket> kvp in _perAppStats)
        {
            perApp[kvp.Key] = kvp.Value.ToSnapshot(kvp.Key);
        }

        return new WmGetObjectMetricsSnapshot(
            TotalAttempts: Interlocked.Read(ref _totalAttempts),
            TriggeredCount: Interlocked.Read(ref _triggeredCount),
            SuccessCount: Interlocked.Read(ref _successCount),
            TimeoutOrFailureCount: Interlocked.Read(ref _failureCount),
            MinElapsedMs: min,
            MeanElapsedMs: mean,
            P95ElapsedMs: p95,
            MaxElapsedMs: max,
            PerApplication: perApp);
    }

    /// <summary>
    /// 按裁决 #13 评估 Chromium / Electron / WebView2 帧可信度：
    /// 非托管 Chromium 或 Electron 一律强制返回 <see cref="FrameTrust.UntrustedOccluded"/> 且不可作为语义验证唯一依据。
    /// </summary>
    public static ChromiumFrameTrustAssessment AssessFrameTrust(
        WindowFramework framework,
        bool isManagedBrowser,
        WindowVisualState visualState)
    {
        if (framework.IsUnmanagedChromiumShell(isManagedBrowser))
        {
            return new ChromiumFrameTrustAssessment(
                FrameTrust: FrameTrust.UntrustedOccluded,
                CanUseAsSoleVerificationBasis: false,
                Rationale: "非托管 Chromium/Electron/Cef 存在遮挡降帧与原生进程隔离限制，强制标记为 untrusted_occluded，绝不作为语义验证唯一依据。");
        }

        if (visualState == WindowVisualState.Minimized)
        {
            return new ChromiumFrameTrustAssessment(
                FrameTrust: FrameTrust.Frozen,
                CanUseAsSoleVerificationBasis: false,
                Rationale: "最小化窗口不产生有效新渲染帧。");
        }

        if (visualState == WindowVisualState.Cloaked)
        {
            return new ChromiumFrameTrustAssessment(
                FrameTrust: FrameTrust.UntrustedOccluded,
                CanUseAsSoleVerificationBasis: false,
                Rationale: "Cloaked 窗口帧内容不可信。");
        }

        if (isManagedBrowser)
        {
            return new ChromiumFrameTrustAssessment(
                FrameTrust: FrameTrust.Trusted,
                CanUseAsSoleVerificationBasis: false,
                Rationale: "已启用 --disable-features=CalculateNativeWinOcclusion 的受控浏览器实例。");
        }

        if (visualState == WindowVisualState.Occluded)
        {
            return new ChromiumFrameTrustAssessment(
                FrameTrust: FrameTrust.UntrustedOccluded,
                CanUseAsSoleVerificationBasis: false,
                Rationale: "未托管遮挡容器仅作保守降级提示。");
        }

        return new ChromiumFrameTrustAssessment(
            FrameTrust: FrameTrust.Trusted,
            CanUseAsSoleVerificationBasis: false,
            Rationale: "可见窗口，需与 UIA/CDP 语义读回交叉验证。");
    }

    private void RecordTriggeredSample(string exeName, bool succeeded, double elapsedMs)
    {
        Interlocked.Increment(ref _triggeredCount);
        if (succeeded)
        {
            Interlocked.Increment(ref _successCount);
        }
        else
        {
            Interlocked.Increment(ref _failureCount);
        }

        lock (_statsLock)
        {
            _triggeredDurations.Add(elapsedMs);
        }

        AppStatsBucket bucket = _perAppStats.GetOrAdd(exeName, static _ => new AppStatsBucket());
        bucket.Record(succeeded, elapsedMs);
    }

    private static string NormalizeExeName(string? exeName) =>
        string.IsNullOrWhiteSpace(exeName) ? string.Empty : Path.GetFileName(exeName.Trim());

    private static (double Min, double Mean, double P95, double Max) ComputePercentiles(double[] samples)
    {
        if (samples.Length == 0)
        {
            return (0, 0, 0, 0);
        }

        Array.Sort(samples);
        double sum = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            sum += samples[i];
        }

        int p95Index = (int)Math.Ceiling(0.95 * samples.Length) - 1;
        p95Index = Math.Clamp(p95Index, 0, samples.Length - 1);
        return (samples[0], sum / samples.Length, samples[p95Index], samples[^1]);
    }

    private sealed class AppStatsBucket
    {
        private readonly Lock _lock = new();
        private readonly List<double> _samples = [];
        private long _success;
        private long _failure;

        public void Record(bool succeeded, double elapsedMs)
        {
            lock (_lock)
            {
                _samples.Add(elapsedMs);
                if (succeeded)
                {
                    _success++;
                }
                else
                {
                    _failure++;
                }
            }
        }

        public WmGetObjectAppMetrics ToSnapshot(string exeName)
        {
            double[] copy;
            long success;
            long failure;
            lock (_lock)
            {
                copy = [.. _samples];
                success = _success;
                failure = _failure;
            }

            (_, double mean, double p95, double max) = ComputePercentiles(copy);
            return new WmGetObjectAppMetrics(
                ExeName: exeName,
                TriggeredCount: copy.Length,
                SuccessCount: success,
                TimeoutOrFailureCount: failure,
                MeanElapsedMs: mean,
                P95ElapsedMs: p95,
                MaxElapsedMs: max);
        }
    }
}
