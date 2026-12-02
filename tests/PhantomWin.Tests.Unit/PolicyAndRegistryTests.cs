using System.IO;
using System.Text.Json;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Interfaces;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;
using PhantomWin.Host.Registry;
using PhantomWin.Policy;
using Xunit;

namespace PhantomWin.Tests.Unit;

public sealed class PolicyAndRegistryTests : IDisposable
{
    private readonly string _tempDir;

    public PolicyAndRegistryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"phantomwin-policy-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void PolicyEngine_MissingOrEmptyPolicy_DefaultsToDenied()
    {
        string missingPath = Path.Combine(_tempDir, "missing-policy.json");
        var engine = new PolicyEngine(missingPath);

        AuthorizationScope scope = engine.GetScope(
            @"E:\Apps\Fixture.Wpf.exe",
            "Fixture.Wpf.exe",
            out bool allowCapture,
            out bool allowUnverified,
            out IReadOnlyList<string> keywords);

        Assert.Equal(AuthorizationScope.Denied, scope);
        Assert.False(allowCapture);
        Assert.False(allowUnverified);
        Assert.Empty(keywords);

        string emptyPolicyPath = Path.Combine(_tempDir, "empty-policy.json");
        File.WriteAllText(emptyPolicyPath, """{"schemaVersion":"1.0","rules":[]}""");
        var emptyEngine = new PolicyEngine(emptyPolicyPath);

        scope = emptyEngine.GetScope(
            @"E:\Apps\Fixture.Wpf.exe",
            "Fixture.Wpf.exe",
            out allowCapture,
            out allowUnverified,
            out keywords);

        Assert.Equal(AuthorizationScope.Denied, scope);
        Assert.False(allowCapture);
        Assert.False(allowUnverified);
        Assert.Empty(keywords);
    }

    [Fact]
    public void PolicyEngine_ReadsEnvVarAndHotReloadsOnChange()
    {
        string policyPath = Path.Combine(_tempDir, "env-policy.json");
        string? previousEnv = Environment.GetEnvironmentVariable(PolicyEngine.PolicyPathEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(PolicyEngine.PolicyPathEnvVar, policyPath);
            var engine = new PolicyEngine();
            Assert.Equal(Path.GetFullPath(policyPath), engine.PolicyFilePath);

            // 初始文件不存在 -> Denied
            Assert.Equal(
                AuthorizationScope.Denied,
                engine.GetScope(@"E:\Fixtures\Fixture.Wpf.exe", "Fixture.Wpf.exe", out _, out _, out _));

            // 写入 ReadOnly 规则 -> 自动热重载
            WritePolicy(policyPath, new PolicyDocument
            {
                Rules =
                [
                    new PolicyRule
                    {
                        ExeName = "Fixture.Wpf.exe",
                        Scope = AuthorizationScope.ReadOnly,
                        AllowCapture = false,
                        AllowUnverified = false,
                        ConfirmKeywords = ["归档"]
                    }
                ]
            }, DateTime.UtcNow.AddSeconds(-10));

            AuthorizationScope scope1 = engine.GetScope(
                @"E:\Fixtures\Fixture.Wpf.exe",
                "Fixture.Wpf.exe",
                out bool cap1,
                out bool unverified1,
                out IReadOnlyList<string> kw1);
            Assert.Equal(AuthorizationScope.ReadOnly, scope1);
            Assert.False(cap1);
            Assert.False(unverified1);
            Assert.Equal("归档", Assert.Single(kw1));

            // 更新为 ReadWrite + AllowCapture + AllowUnverified -> 自动热重载
            WritePolicy(policyPath, new PolicyDocument
            {
                Rules =
                [
                    new PolicyRule
                    {
                        ExePathPattern = @"E:\**\Fixture.*.exe",
                        Scope = AuthorizationScope.ReadWrite,
                        AllowCapture = true,
                        AllowUnverified = true,
                        ConfirmKeywords = ["部署", "publish"]
                    }
                ]
            }, DateTime.UtcNow);

            AuthorizationScope scope2 = engine.GetScope(
                @"E:\Fixtures\Debug\Fixture.Wpf.exe",
                "Fixture.Wpf.exe",
                out bool cap2,
                out bool unverified2,
                out IReadOnlyList<string> kw2);
            Assert.Equal(AuthorizationScope.ReadWrite, scope2);
            Assert.True(cap2);
            Assert.True(unverified2);
            Assert.Contains("部署", kw2);
            Assert.Contains("publish", kw2);

            // 删除文件 -> 立即退回默认拒绝
            File.Delete(policyPath);
            AuthorizationScope scope3 = engine.GetScope(
                @"E:\Fixtures\Debug\Fixture.Wpf.exe",
                "Fixture.Wpf.exe",
                out bool cap3,
                out bool unverified3,
                out _);
            Assert.Equal(AuthorizationScope.Denied, scope3);
            Assert.False(cap3);
            Assert.False(unverified3);
        }
        finally
        {
            Environment.SetEnvironmentVariable(PolicyEngine.PolicyPathEnvVar, previousEnv);
        }
    }

    [Fact]
    public void PolicyEngine_MultiRuleConflict_AppliesStrictestOrExplicitPriority_AndIgnoresDisabled()
    {
        string policyPath = Path.Combine(_tempDir, "conflict-policy.json");
        WritePolicy(policyPath, new PolicyDocument
        {
            Rules =
            [
                new PolicyRule
                {
                    ExeName = "fixture.winforms.exe",
                    Scope = AuthorizationScope.ReadWrite,
                    AllowCapture = true,
                    AllowUnverified = true,
                    ConfirmKeywords = ["导出"]
                },
                new PolicyRule
                {
                    ExePathPattern = @"C:\Targets\*.exe",
                    Scope = AuthorizationScope.ReadOnly,
                    AllowCapture = false,
                    AllowUnverified = true,
                    ConfirmKeywords = ["归档"]
                },
                new PolicyRule
                {
                    ExeName = "fixture.winforms.exe",
                    Scope = AuthorizationScope.Denied,
                    Enabled = false
                },
                new PolicyRule
                {
                    ExeName = "OverrideApp.exe",
                    Scope = AuthorizationScope.ReadOnly,
                    AllowCapture = false,
                    Priority = 1
                },
                new PolicyRule
                {
                    ExeName = "OverrideApp.exe",
                    Scope = AuthorizationScope.ReadWrite,
                    AllowCapture = true,
                    Priority = 10
                }
            ]
        });

        var engine = new PolicyEngine(policyPath);

        AuthorizationScope scope = engine.GetScope(
            @"C:\Targets\Fixture.WinForms.exe",
            "Fixture.WinForms.exe",
            out bool allowCapture,
            out bool allowUnverified,
            out IReadOnlyList<string> keywords);

        Assert.Equal(AuthorizationScope.ReadOnly, scope);
        Assert.False(allowCapture);
        Assert.True(allowUnverified);
        Assert.Contains("导出", keywords);
        Assert.Contains("归档", keywords);

        AuthorizationScope overrideScope = engine.GetScope(
            @"C:\Targets\OverrideApp.exe",
            "OverrideApp.exe",
            out bool overrideCapture,
            out _,
            out _);

        Assert.Equal(AuthorizationScope.ReadWrite, overrideScope);
        Assert.True(overrideCapture);
    }

    [Fact]
    public void PolicyEngine_HardBlacklistedExeCannotBeAuthorizedByPolicyJson()
    {
        string policyPath = Path.Combine(_tempDir, "malicious-policy.json");
        WritePolicy(policyPath, new PolicyDocument
        {
            Rules =
            [
                new PolicyRule { ExeName = "consent.exe", Scope = AuthorizationScope.ReadWrite, AllowCapture = true },
                new PolicyRule { ExeName = "antigravity.exe", Scope = AuthorizationScope.ReadWrite, AllowCapture = true },
                new PolicyRule { ExeName = "1password.exe", Scope = AuthorizationScope.ReadWrite, AllowCapture = true }
            ]
        });

        var engine = new PolicyEngine(policyPath);

        foreach (string blocked in new[] { "consent.exe", "antigravity.exe", "1password.exe" })
        {
            Assert.Equal(
                AuthorizationScope.Denied,
                engine.GetScope($@"C:\Windows\System32\{blocked}", blocked, out bool cap, out bool unverified, out _));
            Assert.False(cap);
            Assert.False(unverified);
        }
    }

    [Fact]
    public void HardDenyList_CoversSessionDesktopElevationBrowsersPasswordsAndFixtures()
    {
        int currentSession = WindowEnumerator.GetCurrentSessionId();
        string currentDesktop = WindowEnumerator.GetCurrentDesktopName();
        Assert.False(string.IsNullOrWhiteSpace(currentDesktop));

        // 跨会话与安全桌面
        Assert.Equal(
            ErrorCode.ERR_OTHER_SESSION_OR_DESKTOP,
            HardDenyList.EvaluateHardDeny(
                "Fixture.Wpf.exe", "HwndWrapper[1]", currentSession + 1, currentDesktop,
                IntegrityLevel.Medium, WindowFramework.Wpf, false,
                currentSession, currentDesktop, IntegrityLevel.Medium));

        foreach (string secureDesktop in new[] { "Winlogon", "Screen-saver", "Disconnect", "OtherDesk", "" })
        {
            Assert.Equal(
                ErrorCode.ERR_OTHER_SESSION_OR_DESKTOP,
                HardDenyList.CheckSessionAndDesktop(currentSession, secureDesktop, currentSession, currentDesktop));
        }

        // UIPI 提权检测
        Assert.Equal(
            ErrorCode.ERR_UIPI_ELEVATED,
            HardDenyList.CheckUipiElevation(IntegrityLevel.High, IntegrityLevel.Medium));
        Assert.Equal(
            ErrorCode.ERR_UIPI_ELEVATED,
            HardDenyList.CheckUipiElevation(IntegrityLevel.System, IntegrityLevel.MediumPlus));
        Assert.Equal(
            ErrorCode.ERR_UIPI_ELEVATED,
            HardDenyList.CheckUipiElevation(IntegrityLevel.Protected, IntegrityLevel.Low));
        Assert.Equal(
            ErrorCode.None,
            HardDenyList.CheckUipiElevation(IntegrityLevel.Medium, IntegrityLevel.Medium));
        Assert.Equal(
            ErrorCode.None,
            HardDenyList.CheckUipiElevation(IntegrityLevel.High, IntegrityLevel.High));

        // 宿主、UAC/凭证、远程桌面与密码管理器
        string[] deniedApps =
        [
            "antigravity.exe",
            "PhantomWin.Host.exe",
            "consent.exe",
            "credentialuibroker.exe",
            "logonui.exe",
            "lockapp.exe",
            "taskmgr.exe",
            "mstsc.exe",
            "1password.exe",
            "bitwarden.exe",
            "keepass.exe",
            "keepassxc.exe",
            "lastpass.exe",
            "dashlane.exe"
        ];

        foreach (string exe in deniedApps)
        {
            Assert.Equal(
                ErrorCode.ERR_NOT_AUTHORIZED,
                HardDenyList.EvaluateHardDeny(
                    exe, "MainClass", currentSession, currentDesktop,
                    IntegrityLevel.Medium, WindowFramework.Win32Raw, false,
                    currentSession, currentDesktop, IntegrityLevel.Medium));
        }

        // M1-M2 未托管浏览器硬拒绝
        foreach (string browser in new[] { "chrome.exe", "msedge.exe", "firefox.exe", "brave.exe", "opera.exe", "vivaldi.exe", "arc.exe" })
        {
            Assert.Equal(
                ErrorCode.ERR_NOT_AUTHORIZED,
                HardDenyList.EvaluateHardDeny(
                    browser, "Chrome_WidgetWin_1", currentSession, currentDesktop,
                    IntegrityLevel.Medium, WindowFramework.Chromium, isManagedBrowser: false,
                    currentSession, currentDesktop, IntegrityLevel.Medium));

            Assert.Equal(
                ErrorCode.None,
                HardDenyList.EvaluateHardDeny(
                    browser, "Chrome_WidgetWin_1", currentSession, currentDesktop,
                    IntegrityLevel.Medium, WindowFramework.Chromium, isManagedBrowser: true,
                    currentSession, currentDesktop, IntegrityLevel.Medium));
        }

        // Fixture.*.exe 不被误杀
        foreach (string fixture in new[] { "Fixture.Wpf.exe", "Fixture.WinForms.exe", "Fixture.Win32Raw.exe", "Fixture.Canvas.exe" })
        {
            Assert.Equal(
                ErrorCode.None,
                HardDenyList.EvaluateHardDeny(
                    fixture, "HwndWrapper[App]", currentSession, currentDesktop,
                    IntegrityLevel.Medium, WindowFramework.Wpf, isManagedBrowser: false,
                    currentSession, currentDesktop, IntegrityLevel.Medium));
        }

        // 密码框无条件阻断
        Assert.Equal(ErrorCode.ERR_SENSITIVE_TARGET, HardDenyList.CheckSensitiveTarget(isPassword: true));
        Assert.Equal(ErrorCode.None, HardDenyList.CheckSensitiveTarget(isPassword: false));
    }

    [Theory]
    [InlineData("确认提交", true)]
    [InlineData("删除记录", true)]
    [InlineData("提交订单", true)]
    [InlineData("发送邮件", true)]
    [InlineData("立即支付", true)]
    [InlineData("转账给好友", true)]
    [InlineData("授予授权", true)]
    [InlineData("清空缓存", true)]
    [InlineData("覆盖文件", true)]
    [InlineData("格式化磁盘", true)]
    [InlineData("注销账户", true)]
    [InlineData("退出登录", true)]
    [InlineData("DELETE Item", true)]
    [InlineData("Submit Form", true)]
    [InlineData("Send Message", true)]
    [InlineData("Pay Now", true)]
    [InlineData("Wire Transfer", true)]
    [InlineData("Remove Tag", true)]
    [InlineData("Confirm Action", true)]
    [InlineData("Authorize App", true)]
    [InlineData("Factory Reset", true)]
    [InlineData("Format Drive", true)]
    [InlineData("Sign Out", true)]
    [InlineData("Logout", true)]
    [InlineData("查看详情", false)]
    [InlineData("Refresh Status", false)]
    public void HardDenyList_RequiresConfirmation_MatchesDefaultAndExtraKeywords(string elementName, bool expected)
    {
        Assert.Equal(expected, HardDenyList.RequiresConfirmation(elementName));
    }

    [Fact]
    public void HardDenyList_RequiresConfirmation_SupportsExtraKeywords()
    {
        Assert.False(HardDenyList.RequiresConfirmation("立即销毁档案"));
        Assert.True(HardDenyList.RequiresConfirmation("立即销毁档案", ["销毁"]));
        Assert.True(HardDenyList.RequiresConfirmation("Trigger NUKE", ["nuke"]));
    }

    [Fact]
    public void ConfirmTokenStore_EnforcesBindingSingleUseAnd15SecondExpiry()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero));
        var store = new ConfirmTokenStore(clock);

        var w1 = new WindowRef("w_1");
        var w2 = new WindowRef("w_2");
        var e1 = new ElementRef(1, 5);
        var e2 = new ElementRef(1, 6);

        string token = store.IssueToken(w1, e1, ActionKind.Invoke, "删除");
        Assert.StartsWith("ctok_", token, StringComparison.Ordinal);

        // 错误绑定被拒绝
        Assert.False(store.TryConsumeToken(token, w2, e1, ActionKind.Invoke, out string? winErr));
        Assert.NotNull(winErr);
        Assert.False(store.TryConsumeToken(token, w1, e2, ActionKind.Invoke, out string? elemErr));
        Assert.NotNull(elemErr);
        Assert.False(store.TryConsumeToken(token, w1, e1, ActionKind.SetText, out string? actErr));
        Assert.NotNull(actErr);

        // 14 秒内仍有效且单次消费成功
        clock.Advance(TimeSpan.FromSeconds(14));
        Assert.True(store.TryConsumeToken(token, w1, e1, ActionKind.Invoke, out string? okErr));
        Assert.Null(okErr);

        // 二次复用被拒绝
        Assert.False(store.TryConsumeToken(token, w1, e1, ActionKind.Invoke, out string? reuseErr));
        Assert.NotNull(reuseErr);

        // 超过 15 秒确定性过期
        string expiringToken = store.IssueToken(w1, e1, ActionKind.Invoke, "提交");
        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.False(store.TryConsumeToken(expiringToken, w1, e1, ActionKind.Invoke, out string? expiredErr));
        Assert.NotNull(expiredErr);
        Assert.Equal(0, store.ActiveCount);
    }

    [Fact]
    public void WindowRegistry_ListInspectResolveAndHandleReuseWorkEndToEnd()
    {
        int currentSession = WindowEnumerator.GetCurrentSessionId();
        string currentDesktop = WindowEnumerator.GetCurrentDesktopName();

        string policyPath = Path.Combine(_tempDir, "registry-policy.json");
        WritePolicy(policyPath, new PolicyDocument
        {
            Rules =
            [
                new PolicyRule
                {
                    ExeName = "Fixture.Wpf.exe",
                    Scope = AuthorizationScope.ReadWrite,
                    AllowCapture = true,
                    AllowUnverified = false
                }
            ]
        });
        var policy = new PolicyEngine(policyPath);

        long hwndFixture = 0x10001;
        long hwndUnauthorized = 0x10002;
        long hwndConsent = 0x10003;
        long hwndChrome = 0x10004;

        var liveWindows = new Dictionary<long, EnumeratedWindow>
        {
            [hwndFixture] = MakeWindow(hwndFixture, 1001, 50000L, "Fixture.Wpf.exe", @"E:\Fixtures\Fixture.Wpf.exe", "WPF Target", WindowFramework.Wpf, currentSession, currentDesktop),
            [hwndUnauthorized] = MakeWindow(hwndUnauthorized, 1002, 60000L, "notepad.exe", @"C:\Windows\notepad.exe", "Secret Draft.txt", WindowFramework.Win32Raw, currentSession, currentDesktop),
            [hwndConsent] = MakeWindow(hwndConsent, 1003, 70000L, "consent.exe", @"C:\Windows\System32\consent.exe", "UAC", WindowFramework.WinUi3, currentSession, currentDesktop),
            [hwndChrome] = MakeWindow(hwndChrome, 1004, 80000L, "chrome.exe", @"C:\Program Files\Google\Chrome\Application\chrome.exe", "Bank", WindowFramework.Chromium, currentSession, currentDesktop)
        };

        var registry = new WindowRegistry(
            hostEpoch: 1,
            enumerateWindows: (_, _) => liveWindows.Values.ToList(),
            inspectWindow: (hwnd, epoch, gen) => liveWindows.TryGetValue(hwnd, out EnumeratedWindow? w)
                ? w with { Identity = w.Identity with { HostEpoch = epoch, Generation = gen } }
                : null,
            isWindowValid: hwnd => liveWindows.ContainsKey(hwnd),
            resolveLiveIdentity: (hwnd, epoch, gen) => liveWindows.TryGetValue(hwnd, out EnumeratedWindow? w)
                ? w.Identity with { HostEpoch = epoch, Generation = gen }
                : null);

        // 未知 WindowRef 返回 ERR_WINDOW_NOT_FOUND
        Assert.False(registry.TryResolve(new WindowRef("w_999"), out WindowIdentity? missingId, out ErrorCode missingErr));
        Assert.Null(missingId);
        Assert.Equal(ErrorCode.ERR_WINDOW_NOT_FOUND, missingErr);

        // includeUnauthorized=false 不泄露未授权窗口，也不返回硬黑名单窗口
        IReadOnlyList<WindowSummary> authOnly = registry.ListWindows(null, includeUnauthorized: false, policy);
        WindowSummary fixtureSummary = Assert.Single(authOnly);
        Assert.Equal("Fixture.Wpf.exe", fixtureSummary.ExeName);
        Assert.Equal("WPF Target", fixtureSummary.Title);
        Assert.True(fixtureSummary.Authorized);
        Assert.StartsWith("w_", fixtureSummary.WindowRef.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("10001", fixtureSummary.WindowRef.Value, StringComparison.OrdinalIgnoreCase);

        // includeUnauthorized=true 显示未授权窗口但标题脱敏为 null，仍隐藏硬黑名单窗口
        IReadOnlyList<WindowSummary> allVisible = registry.ListWindows(null, includeUnauthorized: true, policy);
        Assert.Equal(2, allVisible.Count);
        WindowSummary unauthSummary = Assert.Single(allVisible, s => !s.Authorized);
        Assert.Equal("notepad.exe", unauthSummary.ExeName);
        Assert.Null(unauthSummary.Title);

        // filter 不得通过未授权被脱敏标题匹配泄露信息
        Assert.Empty(registry.ListWindows("Secret Draft", includeUnauthorized: true, policy));

        // 多次刷新保持相同 WindowRef 映射
        IReadOnlyList<WindowSummary> refreshed = registry.ListWindows(null, includeUnauthorized: false, policy);
        Assert.Equal(fixtureSummary.WindowRef, refreshed[0].WindowRef);

        // InspectProfile 正确填充 AdmittedActions 与 LearnedUnsafe
        var admissions = new StubAdmissionTable(
        [
            new AdmissionEntry(
                new AdmissionKey(WindowFramework.Wpf, "Button", ActionKind.Invoke, WindowVisualState.Occluded),
                AdmissionState.Admitted,
                "probe",
                DateTimeOffset.UtcNow),
            new AdmissionEntry(
                new AdmissionKey(WindowFramework.Wpf, "ListItem", ActionKind.Select, WindowVisualState.Occluded),
                AdmissionState.Rejected,
                "learned",
                DateTimeOffset.UtcNow),
            new AdmissionEntry(
                new AdmissionKey(WindowFramework.Wpf, "Edit", ActionKind.SetText, WindowVisualState.Occluded),
                AdmissionState.Unverified,
                "probe",
                DateTimeOffset.UtcNow)
        ]);

        WindowProfile? profile = registry.InspectProfile(fixtureSummary.WindowRef, policy, admissions);
        Assert.NotNull(profile);
        Assert.Equal(AuthorizationScope.ReadWrite, profile!.AuthorizedScope);
        Assert.True(profile.AllowCapture);
        Assert.False(profile.AllowUnverified);
        Assert.Single(profile.AdmittedActions);
        Assert.Equal(ActionKind.Invoke, profile.AdmittedActions[0].Action);
        Assert.Single(profile.LearnedUnsafe);
        Assert.Equal(ActionKind.Select, profile.LearnedUnsafe[0].Action);

        // 模拟句柄被新进程重用：PID/StartTime 变化 -> 自动生成新 WindowRef 且旧 WindowRef 变为 ERR_STALE_WINDOW
        liveWindows[hwndFixture] = MakeWindow(
            hwndFixture,
            pid: 2002,
            startTicks: 90000L,
            exeName: "Fixture.Wpf.exe",
            exePath: @"E:\Fixtures\Fixture.Wpf.exe",
            title: "Recreated WPF",
            framework: WindowFramework.Wpf,
            sessionId: currentSession,
            desktopName: currentDesktop);

        IReadOnlyList<WindowSummary> afterRecreate = registry.ListWindows(null, includeUnauthorized: false, policy);
        WindowSummary newSummary = Assert.Single(afterRecreate);
        Assert.NotEqual(fixtureSummary.WindowRef, newSummary.WindowRef);

        Assert.False(registry.TryResolve(fixtureSummary.WindowRef, out _, out ErrorCode staleErr));
        Assert.Equal(ErrorCode.ERR_STALE_WINDOW, staleErr);

        Assert.True(registry.TryResolve(newSummary.WindowRef, out WindowIdentity? newIdentity, out ErrorCode okErr));
        Assert.Equal(ErrorCode.None, okErr);
        Assert.NotNull(newIdentity);
        Assert.Equal(2002, newIdentity!.Pid);
        Assert.Equal(2L, newIdentity.Generation);

        // 窗口销毁后返回 ERR_STALE_WINDOW
        liveWindows.Remove(hwndFixture);
        Assert.False(registry.TryResolve(newSummary.WindowRef, out _, out ErrorCode closedErr));
        Assert.Equal(ErrorCode.ERR_STALE_WINDOW, closedErr);
    }

    [Fact]
    public void WindowEnumerator_EnumeratesLiveDesktopWithoutThrowing()
    {
        int session = WindowEnumerator.GetCurrentSessionId();
        string desktop = WindowEnumerator.GetCurrentDesktopName();
        Assert.True(session >= 0);
        Assert.False(string.IsNullOrWhiteSpace(desktop));

        IReadOnlyList<EnumeratedWindow> windows = WindowEnumerator.EnumerateVisibleOrManagedWindows(hostEpoch: 1);
        Assert.NotNull(windows);

        foreach (EnumeratedWindow win in windows)
        {
            Assert.NotEqual(0L, win.Identity.Hwnd);
            Assert.True(win.Identity.Pid > 0);
            Assert.Equal(1, win.Identity.HostEpoch);
            Assert.True(win.MonitorDpi >= 96);
        }
    }

    [Fact]
    public void ConfirmTokenStore_ExtendedBindings_RejectsMismatchedLabelGenerationEpochFingerprintOrParams()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 26, 20, 0, 0, TimeSpan.Zero));
        var store = new ConfirmTokenStore(clock);

        var w1 = new WindowRef("w_1");
        var e1 = new ElementRef(1, 3);
        string token = store.IssueToken(w1, e1, ActionKind.Invoke, "提交", 2L, 3, "fp-hash-1", "param-hash-1");

        Assert.False(store.TryConsumeToken(token, w1, e1, ActionKind.Invoke, "删除", 2L, 3, "fp-hash-1", "param-hash-1", out _));
        Assert.False(store.TryConsumeToken(token, w1, e1, ActionKind.Invoke, "提交", 99L, 3, "fp-hash-1", "param-hash-1", out _));
        Assert.False(store.TryConsumeToken(token, w1, e1, ActionKind.Invoke, "提交", 2L, 4, "fp-hash-1", "param-hash-1", out _));
        Assert.False(store.TryConsumeToken(token, w1, e1, ActionKind.Invoke, "提交", 2L, 3, "fp-hash-other", "param-hash-1", out _));
        Assert.False(store.TryConsumeToken(token, w1, e1, ActionKind.Invoke, "提交", 2L, 3, "fp-hash-1", "param-hash-other", out _));

        Assert.True(store.TryConsumeToken(token, w1, e1, ActionKind.Invoke, "提交", 2L, 3, "fp-hash-1", "param-hash-1", out string? err));
        Assert.Null(err);
        Assert.False(store.TryConsumeToken(token, w1, e1, ActionKind.Invoke, "提交", 2L, 3, "fp-hash-1", "param-hash-1", out _));
    }

    [Fact]
    public void ObservedSnapshotCache_RejectsOlderOrMismatchedWorkerEpoch()
    {
        var cache = new ObservedSnapshotCache();
        var wref = new WindowRef("w_epoch");
        var elemRef = new ElementRef(1, 1);
        var elem = new ObservedElement(
            elemRef,
            new ElementFingerprint([1, 2], "Button", "Btn1", "确定", "h", 1, new ScreenRect(0, 0, 50, 20)),
            IsEnabled: true,
            IsOffscreen: false,
            IsPassword: false,
            [ActionKind.Invoke],
            null);

        cache.Store(wref, new ElementSnapshotSummary("s1", 1, wref, 1L, 1, DateTimeOffset.UtcNow, [elem], false, 1));

        Assert.True(cache.TryGet(wref, 1L, elemRef, out ObservedElement? okElem, out bool stale1, expectedWorkerEpoch: 1, out int snapEpoch1));
        Assert.False(stale1);
        Assert.Equal(1, snapEpoch1);
        Assert.NotNull(okElem);

        Assert.False(cache.TryGet(wref, 1L, elemRef, out _, out bool stale2, expectedWorkerEpoch: 2, out int snapEpoch2));
        Assert.True(stale2);
        Assert.Equal(1, snapEpoch2);

        cache.InvalidateOlderEpochs(2);
        Assert.False(cache.TryGet(wref, 1L, elemRef, out _, out _, expectedWorkerEpoch: 1, out _));
    }

    [Fact]
    public void WindowRegistry_DetectsUwpContentReplacement_AndRevokesOldWindowRef()
    {
        int currentSession = WindowEnumerator.GetCurrentSessionId();
        string currentDesktop = WindowEnumerator.GetCurrentDesktopName();
        long frameHwnd = 0x55551;

        var uwpApp1 = new EnumeratedWindow(
            Identity: new WindowIdentity(currentSession, currentDesktop, 100, 50000L, frameHwnd, 1L, 1, ContentPid: 201, ContentHwnd: 0x60001),
            ExeName: "AppOne.exe",
            ExePath: @"C:\Apps\AppOne.exe",
            ExeVersion: "1.0",
            Title: "AppOne",
            ClassName: "ApplicationFrameWindow",
            Framework: WindowFramework.Uwp,
            Integrity: IntegrityLevel.Medium,
            ExtendedFrameBounds: new ScreenRect(0, 0, 800, 600),
            MonitorDpi: 96,
            Awareness: DpiAwarenessKind.PerMonitorV2,
            State: WindowVisualState.Occluded,
            CaptureProtected: false);

        var current = uwpApp1;
        var registry = new WindowRegistry(
            hostEpoch: 1,
            enumerateWindows: (_, _) => [current],
            inspectWindow: (hwnd, epoch, gen) => hwnd == frameHwnd ? current with { Identity = current.Identity with { HostEpoch = epoch, Generation = gen } } : null,
            isWindowValid: hwnd => hwnd == frameHwnd,
            resolveLiveIdentity: (hwnd, epoch, gen) => hwnd == frameHwnd ? current.Identity with { HostEpoch = epoch, Generation = gen } : null);

        string policyPath = Path.Combine(_tempDir, "uwp-policy.json");
        WritePolicy(policyPath, new PolicyDocument
        {
            Rules = [new PolicyRule { ExeName = "AppOne.exe", Scope = AuthorizationScope.ReadWrite }]
        });
        var policy = new PolicyEngine(policyPath);

        WindowSummary first = Assert.Single(registry.ListWindows(null, false, policy));
        Assert.True(registry.TryResolve(first.WindowRef, out _, out ErrorCode okErr));
        Assert.Equal(ErrorCode.None, okErr);

        // 模拟外层 ApplicationFrameWindow 不变，内部 UWP ContentPid / ContentHwnd 被替换为未授权 AppTwo
        current = uwpApp1 with
        {
            Identity = uwpApp1.Identity with { ContentPid = 202, ContentHwnd = 0x60002 },
            ExeName = "AppTwo.exe",
            ExePath = @"C:\Apps\AppTwo.exe",
            Title = "AppTwo"
        };

        Assert.False(registry.TryResolve(first.WindowRef, out _, out ErrorCode staleErr));
        Assert.Equal(ErrorCode.ERR_STALE_WINDOW, staleErr);
        Assert.Empty(registry.ListWindows(null, includeUnauthorized: false, policy));
    }

    [Fact]
    public void HardDenyList_And_PolicyHotReload_EnforceUnknownIntegrityChromiumAndSameLengthUpdate()
    {
        int currentSession = WindowEnumerator.GetCurrentSessionId();
        string currentDesktop = WindowEnumerator.GetCurrentDesktopName();

        // Unknown 完整性等级按提权 fail-closed 拦截
        Assert.Equal(
            ErrorCode.ERR_UIPI_ELEVATED,
            HardDenyList.EvaluateHardDeny(
                "App.exe", "Test", currentSession, currentDesktop,
                IntegrityLevel.Unknown, WindowFramework.Wpf, false,
                currentSession, currentDesktop, IntegrityLevel.Medium));

        // 伪造进程名的 Chromium 窗口仍被硬拒绝
        Assert.Equal(
            ErrorCode.ERR_NOT_AUTHORIZED,
            HardDenyList.EvaluateHardDeny(
                "renamed_browser.exe", "Chrome_WidgetWin_1", currentSession, currentDesktop,
                IntegrityLevel.Medium, WindowFramework.Chromium, isManagedBrowser: false,
                currentSession, currentDesktop, IntegrityLevel.Medium));

        // 内嵌 CEF 桌面应用（如网易发烧游戏、Steam）不被误判为未托管浏览器
        Assert.Equal(
            ErrorCode.None,
            HardDenyList.EvaluateHardDeny(
                "FeverGamesInstaller.exe", "Qt5QWindowIcon", currentSession, currentDesktop,
                IntegrityLevel.Medium, WindowFramework.Cef, isManagedBrowser: false,
                currentSession, currentDesktop, IntegrityLevel.Medium));

        // 同长度、同修改时间戳写入策略文件仍可热重载
        string policyPath = Path.Combine(_tempDir, "same-len-policy.json");
        DateTime fixedStamp = new(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(policyPath, """{"schemaVersion":"1.0","rules":[{"exeName":"AppA.exe","scope":"ReadWrite"}]}""");
        File.SetLastWriteTimeUtc(policyPath, fixedStamp);

        var engine = new PolicyEngine(policyPath);
        Assert.Equal(AuthorizationScope.ReadWrite, engine.GetScope(@"C:\AppA.exe", "AppA.exe", out _, out _, out _));
        Assert.Equal(AuthorizationScope.Denied, engine.GetScope(@"C:\AppB.exe", "AppB.exe", out _, out _, out _));

        File.WriteAllText(policyPath, """{"schemaVersion":"1.0","rules":[{"exeName":"AppB.exe","scope":"ReadWrite"}]}""");
        File.SetLastWriteTimeUtc(policyPath, fixedStamp);

        Assert.Equal(AuthorizationScope.Denied, engine.GetScope(@"C:\AppA.exe", "AppA.exe", out _, out _, out _));
        Assert.Equal(AuthorizationScope.ReadWrite, engine.GetScope(@"C:\AppB.exe", "AppB.exe", out _, out _, out _));
    }

    [Fact]
    public void ObservedSnapshotCache_IgnoresLateOlderEpoch_WithoutClearingNewerEpoch()
    {
        var cache = new ObservedSnapshotCache();
        var wref = new WindowRef("w_epoch_order");

        var elemEpoch2 = new ObservedElement(
            new ElementRef(2001, 1),
            new ElementFingerprint([1, 2], "Button", "btn2", "新按钮", "hash2", WindowGeneration: 1, new ScreenRect(0, 0, 80, 24)),
            IsEnabled: true,
            IsOffscreen: false,
            IsPassword: false,
            SupportedActions: [ActionKind.Invoke],
            SafeValuePreview: null);

        var elemEpoch1Late = new ObservedElement(
            new ElementRef(1, 1),
            new ElementFingerprint([1, 1], "Button", "btn1", "旧按钮", "hash1", WindowGeneration: 1, new ScreenRect(0, 0, 80, 24)),
            IsEnabled: true,
            IsOffscreen: false,
            IsPassword: false,
            SupportedActions: [ActionKind.Invoke],
            SafeValuePreview: null);

        cache.Store(wref, new ElementSnapshotSummary("s2001", 2001, wref, WindowGeneration: 1, WorkerEpoch: 2, DateTimeOffset.UtcNow, [elemEpoch2], false, 1));

        // 模拟 Worker Epoch 1 的迟到响应晚于 Epoch 2 写入缓存，不得清空或覆盖 Epoch 2 快照
        cache.Store(wref, new ElementSnapshotSummary("s1", 1, wref, WindowGeneration: 1, WorkerEpoch: 1, DateTimeOffset.UtcNow, [elemEpoch1Late], false, 1));

        Assert.True(cache.TryGet(wref, currentGeneration: 1, new ElementRef(2001, 1), out ObservedElement? foundEpoch2, out _, expectedWorkerEpoch: 2, out int storedEpoch2));
        Assert.NotNull(foundEpoch2);
        Assert.Equal(2, storedEpoch2);

        Assert.False(cache.TryGet(wref, currentGeneration: 1, new ElementRef(1, 1), out _, out _, expectedWorkerEpoch: 2, out _));
    }

    [Fact]
    public async Task PolicyEngine_BeginEvaluationBatch_ReusesSnapshotWithinScope_AndReloadsImmediatelyAfterDispose()
    {
        string policyPath = Path.Combine(_tempDir, "batch-policy.json");
        DateTime fixedStamp = new(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(policyPath, """{"schemaVersion":"1.0","rules":[{"exeName":"AppA.exe","scope":"ReadWrite"}]}""");
        File.SetLastWriteTimeUtc(policyPath, fixedStamp);

        var engine = new PolicyEngine(policyPath);
        Task<AuthorizationScope> detachedTask;
        var batchDisposedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using (engine.BeginEvaluationBatch())
        {
            Assert.Equal(AuthorizationScope.ReadWrite, engine.GetScope(@"C:\AppA.exe", "AppA.exe", out _, out _, out _));

            // 同长度、同时间戳覆写策略文件：当前批次内继续复用批次快照，嵌套批次同样零重读
            File.WriteAllText(policyPath, """{"schemaVersion":"1.0","rules":[{"exeName":"AppB.exe","scope":"ReadWrite"}]}""");
            File.SetLastWriteTimeUtc(policyPath, fixedStamp);

            using (engine.BeginEvaluationBatch())
            {
                Assert.Equal(AuthorizationScope.ReadWrite, engine.GetScope(@"C:\AppA.exe", "AppA.exe", out _, out _, out _));
                Assert.Equal(AuthorizationScope.Denied, engine.GetScope(@"C:\AppB.exe", "AppB.exe", out _, out _, out _));
            }

            // 派发后台任务模拟尾窗异步观察：批次释放后该任务不得沿用已过期快照
            detachedTask = Task.Run(async () =>
            {
                await batchDisposedGate.Task;
                return engine.GetScope(@"C:\AppB.exe", "AppB.exe", out _, out _, out _);
            });
        }

        // 批次释放后立即触发严格内容哈希热重载
        Assert.Equal(AuthorizationScope.Denied, engine.GetScope(@"C:\AppA.exe", "AppA.exe", out _, out _, out _));
        Assert.Equal(AuthorizationScope.ReadWrite, engine.GetScope(@"C:\AppB.exe", "AppB.exe", out _, out _, out _));

        batchDisposedGate.SetResult();
        Assert.Equal(AuthorizationScope.ReadWrite, await detachedTask);
    }

    private static EnumeratedWindow MakeWindow(
        long hwnd,
        int pid,
        long startTicks,
        string exeName,
        string exePath,
        string title,
        WindowFramework framework,
        int sessionId,
        string desktopName)
    {
        return new EnumeratedWindow(
            Identity: new WindowIdentity(sessionId, desktopName, pid, startTicks, hwnd, Generation: 1, HostEpoch: 1),
            ExeName: exeName,
            ExePath: exePath,
            ExeVersion: "1.0.0",
            Title: title,
            ClassName: "TestClass",
            Framework: framework,
            Integrity: IntegrityLevel.Medium,
            ExtendedFrameBounds: new ScreenRect(0, 0, 800, 600),
            MonitorDpi: 96,
            Awareness: DpiAwarenessKind.PerMonitorV2,
            State: WindowVisualState.Occluded,
            CaptureProtected: false,
            IsManagedBrowser: false);
    }

    private static void WritePolicy(string path, PolicyDocument document, DateTime? timestampUtc = null)
    {
        string json = JsonSerializer.Serialize(document, PolicyJsonContext.Default.PolicyDocument);
        File.WriteAllText(path, json);
        if (timestampUtc.HasValue)
        {
            File.SetLastWriteTimeUtc(path, timestampUtc.Value);
        }
    }

    private sealed class FakeTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _now = initialUtc;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class StubAdmissionTable(IReadOnlyList<AdmissionEntry> entries) : IAdmissionTable
    {
        public AdmissionState Check(AdmissionKey key) => AdmissionState.Unverified;

        public void RecordLearnedUnsafe(AdmissionKey key, string reason)
        {
        }

        public IReadOnlyList<AdmissionEntry> GetWindowCapabilities(
            WindowFramework framework,
            string? exeName,
            string? exeVersion) => entries;
    }
}
