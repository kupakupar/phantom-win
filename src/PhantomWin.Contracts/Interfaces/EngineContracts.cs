using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;

namespace PhantomWin.Contracts.Interfaces;

public interface IWindowRegistry
{
    IReadOnlyList<WindowSummary> ListWindows(string? filter, bool includeUnauthorized, IPolicyEngine policy);
    bool TryResolve(WindowRef windowRef, out WindowIdentity? identity, out ErrorCode error);
    WindowProfile? InspectProfile(WindowRef windowRef, IPolicyEngine policy, IAdmissionTable admissions);
}

public interface IUiaEngine
{
    Task<ElementSnapshotSummary> ObserveTreeAsync(
        WindowIdentity target,
        string? query,
        ElementRef? scopeElement,
        int maxNodes,
        int maxDepth,
        CancellationToken ct);

    Task<OperationResult> ExecuteAsync(
        string operationId,
        WindowRef windowRef,
        WindowIdentity target,
        int workerEpoch,
        ElementRef elementRef,
        ActionKind action,
        string? textValue,
        bool? desiredToggle,
        double? scrollH,
        double? scrollV,
        CancellationToken ct);
}

public interface IGuardMonitor : IDisposable
{
    void Start();
    IDisposable BeginObservation(string operationId, WindowIdentity target);
    Task<IReadOnlyList<GuardEventRecord>> CompleteObservationAsync(string operationId, int tailWindowMs, CancellationToken ct);
    bool IsGlobalFrozen { get; }
    bool IsWindowFrozen(WindowRef windowRef);
}

public interface IAdmissionTable
{
    AdmissionState Check(AdmissionKey key);
    void RecordLearnedUnsafe(AdmissionKey key, string reason);
    IReadOnlyList<AdmissionEntry> GetWindowCapabilities(WindowFramework framework, string? exeName, string? exeVersion);
}

public interface IPolicyEngine
{
    bool IsHardBlacklisted(string exeName, string className, int sessionId, string desktopName, IntegrityLevel integrity, WindowFramework framework, bool isManagedBrowser);
    AuthorizationScope GetScope(string exePath, string exeName, out bool allowCapture, out bool allowUnverified, out IReadOnlyList<string> confirmKeywords);
    bool RequiresConfirmation(string elementName, IReadOnlyList<string> extraKeywords);
    bool IsBackgroundClickAllowed(string exePath, string exeName) => false;
    bool IsPermissiveMode => false;
    bool IsFocusFallbackAllowed => false;
    bool IsGuardFreezeDisabled => false;
}

public interface ICaptureEngine
{
    Task<CaptureFrameResult> CaptureAsync(WindowIdentity target, ScreenRect? region, CancellationToken ct);
}

public interface IOcrEngine
{
    Task<IReadOnlyList<(string Text, FramePx TopLeft, FramePx BottomRight)>> RecognizeAsync(byte[] bgraPixels, int width, int height, CancellationToken ct);
}
