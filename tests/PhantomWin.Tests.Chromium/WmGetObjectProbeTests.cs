using PhantomWin.Adapters.Chromium.Accessibility;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using Xunit;

namespace PhantomWin.Tests.Chromium;

public sealed class WmGetObjectProbeTests
{
    [Fact]
    public void Probe_IsDisabledByDefaultAndForbidsGlobalDefaultEnablement()
    {
        var messenger = new FakeWindowGetObjectMessenger();
        var probe = new WmGetObjectProbe(messenger: messenger);

        Assert.False(probe.IsGlobalDefaultEnabled);
        Assert.Throws<ArgumentException>(() => new WmGetObjectProbe(new WmGetObjectProbeOptions
        {
            EnabledByDefault = true
        }));

        // 未显式 opt-in 时绝不发送 WM_GETOBJECT
        WmGetObjectProbeResult result = probe.ProbeIfAllowlisted(0x1234, "msedge.exe", explicitOptIn: false);
        Assert.False(result.Triggered);
        Assert.False(result.Succeeded);
        Assert.Equal("GlobalDefaultDisabled", result.SkipReason);
        Assert.Equal(0, result.ElapsedMs);
        Assert.Equal(0, messenger.SendCount);

        WmGetObjectMetricsSnapshot metrics = probe.GetMetricsSnapshot();
        Assert.Equal(1, metrics.TotalAttempts);
        Assert.Equal(0, metrics.TriggeredCount);
    }

    [Fact]
    public void Probe_RequiresAllowlistEvenWhenExplicitlyOptedIn()
    {
        var messenger = new FakeWindowGetObjectMessenger();
        var probe = new WmGetObjectProbe(
            new WmGetObjectProbeOptions
            {
                AllowedExeNames = new HashSet<string>(["Fixture.WebView2.exe"], StringComparer.OrdinalIgnoreCase)
            },
            messenger);

        WmGetObjectProbeResult blocked = probe.ProbeIfAllowlisted(0x2000, "notepad.exe", explicitOptIn: true);
        Assert.False(blocked.Triggered);
        Assert.Equal(ErrorCode.ERR_NOT_AUTHORIZED, blocked.ErrorCode);
        Assert.Equal("NotInAllowlist", blocked.SkipReason);
        Assert.Equal(0, messenger.SendCount);
    }

    [Fact]
    public void Probe_TriggersOnlyForAllowlistedOptInAndTracksTimingMetricsPerApplication()
    {
        var messenger = new FakeWindowGetObjectMessenger
        {
            SimulatedResults = new Queue<(bool Success, nint RawResult, int DelayMs)>([
                (true, 101, 4),
                (true, 102, 8),
                (false, 0, 2)
            ])
        };

        var probe = new WmGetObjectProbe(
            new WmGetObjectProbeOptions
            {
                AllowedExeNames = new HashSet<string>(["msedge.exe", "electron-app.exe"], StringComparer.OrdinalIgnoreCase),
                TimeoutMs = 250
            },
            messenger);

        WmGetObjectProbeResult r1 = probe.ProbeIfAllowlisted(0x3001, @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", explicitOptIn: true);
        WmGetObjectProbeResult r2 = probe.ProbeIfAllowlisted(0x3002, "msedge.exe", explicitOptIn: true);
        WmGetObjectProbeResult r3 = probe.ProbeIfAllowlisted(0x3003, "electron-app.exe", explicitOptIn: true);

        Assert.True(r1.Triggered);
        Assert.True(r1.Succeeded);
        Assert.Equal(101, r1.RawResult);
        Assert.Equal(ErrorCode.None, r1.ErrorCode);

        Assert.True(r2.Triggered);
        Assert.True(r2.Succeeded);

        Assert.True(r3.Triggered);
        Assert.False(r3.Succeeded);
        Assert.Equal(ErrorCode.ERR_TARGET_HUNG, r3.ErrorCode);

        Assert.Equal(3, messenger.SendCount);

        WmGetObjectMetricsSnapshot snapshot = probe.GetMetricsSnapshot();
        Assert.Equal(3, snapshot.TotalAttempts);
        Assert.Equal(3, snapshot.TriggeredCount);
        Assert.Equal(2, snapshot.SuccessCount);
        Assert.Equal(1, snapshot.TimeoutOrFailureCount);
        Assert.True(snapshot.MinElapsedMs >= 0);
        Assert.True(snapshot.MaxElapsedMs >= snapshot.P95ElapsedMs);
        Assert.True(snapshot.P95ElapsedMs >= snapshot.MeanElapsedMs || snapshot.TriggeredCount <= 3);

        Assert.True(snapshot.PerApplication.TryGetValue("msedge.exe", out WmGetObjectAppMetrics? edgeStats));
        Assert.Equal(2, edgeStats.TriggeredCount);
        Assert.Equal(2, edgeStats.SuccessCount);
        Assert.Equal(0, edgeStats.TimeoutOrFailureCount);

        Assert.True(snapshot.PerApplication.TryGetValue("electron-app.exe", out WmGetObjectAppMetrics? electronStats));
        Assert.Equal(1, electronStats.TriggeredCount);
        Assert.Equal(0, electronStats.SuccessCount);
        Assert.Equal(1, electronStats.TimeoutOrFailureCount);
    }

    [Fact]
    public void Probe_HandlesInvalidWindowSafely()
    {
        var messenger = new FakeWindowGetObjectMessenger { WindowIsValid = false };
        var probe = new WmGetObjectProbe(
            new WmGetObjectProbeOptions
            {
                AllowedExeNames = new HashSet<string>(["msedge.exe"], StringComparer.OrdinalIgnoreCase)
            },
            messenger);

        WmGetObjectProbeResult res = probe.ProbeIfAllowlisted(0x9999, "msedge.exe", explicitOptIn: true);
        Assert.False(res.Triggered);
        Assert.Equal(ErrorCode.ERR_STALE_WINDOW, res.ErrorCode);
        Assert.Equal("InvalidWindow", res.SkipReason);
        Assert.Equal(0, messenger.SendCount);
    }

    [Fact]
    public void AssessFrameTrust_ForcesUntrustedOccludedForUnmanagedChromiumAndElectron()
    {
        WindowVisualState[] allStates =
        [
            WindowVisualState.Visible,
            WindowVisualState.Occluded,
            WindowVisualState.Minimized,
            WindowVisualState.Cloaked
        ];

        foreach (WindowVisualState state in allStates)
        {
            ChromiumFrameTrustAssessment chromium = WmGetObjectProbe.AssessFrameTrust(
                WindowFramework.Chromium,
                isManagedBrowser: false,
                state);
            Assert.Equal(FrameTrust.UntrustedOccluded, chromium.FrameTrust);
            Assert.False(chromium.CanUseAsSoleVerificationBasis);

            ChromiumFrameTrustAssessment electron = WmGetObjectProbe.AssessFrameTrust(
                WindowFramework.Electron,
                isManagedBrowser: false,
                state);
            Assert.Equal(FrameTrust.UntrustedOccluded, electron.FrameTrust);
            Assert.False(electron.CanUseAsSoleVerificationBasis);
        }

        ChromiumFrameTrustAssessment managedOccluded = WmGetObjectProbe.AssessFrameTrust(
            WindowFramework.Chromium,
            isManagedBrowser: true,
            WindowVisualState.Occluded);
        Assert.Equal(FrameTrust.Trusted, managedOccluded.FrameTrust);
        Assert.False(managedOccluded.CanUseAsSoleVerificationBasis);
    }

    private sealed class FakeWindowGetObjectMessenger : IWindowGetObjectMessenger
    {
        public bool WindowIsValid { get; set; } = true;
        public int SendCount { get; private set; }
        public Queue<(bool Success, nint RawResult, int DelayMs)> SimulatedResults { get; set; } = new();

        public bool IsWindowValid(long hwnd) => WindowIsValid && hwnd != 0;

        public bool TrySendWmGetObject(long hwnd, int timeoutMs, out nint result)
        {
            SendCount++;
            if (SimulatedResults.Count > 0)
            {
                var next = SimulatedResults.Dequeue();
                if (next.DelayMs > 0)
                {
                    Thread.Sleep(next.DelayMs);
                }

                result = next.RawResult;
                return next.Success;
            }

            result = 1;
            return true;
        }
    }
}
