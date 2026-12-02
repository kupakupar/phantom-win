using System.Text.Json;
using PhantomWin.Contracts.Configuration;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Contracts.Serialization;
using PhantomWin.Core.Identity;
using PhantomWin.Guard;
using PhantomWin.Host.Ledger;
using PhantomWin.Host.Supervision;
using PhantomWin.Policy;
using Xunit;

namespace PhantomWin.Tests.Unit;

public sealed class SsotDomainRulesTests
{
    [Theory]
    [InlineData(WindowFramework.Chromium, true)]
    [InlineData(WindowFramework.Electron, true)]
    [InlineData(WindowFramework.WebView2, true)]
    [InlineData(WindowFramework.Cef, true)]
    [InlineData(WindowFramework.Win32Raw, false)]
    [InlineData(WindowFramework.Wpf, false)]
    [InlineData(WindowFramework.WinForms, false)]
    [InlineData(WindowFramework.Uwp, false)]
    [InlineData(WindowFramework.WinUi3, false)]
    [InlineData(WindowFramework.Canvas, false)]
    [InlineData(WindowFramework.Unknown, false)]
    public void WindowFrameworkExtensions_IsChromiumEngine_MatchesExpected(WindowFramework framework, bool expected)
    {
        Assert.Equal(expected, framework.IsChromiumEngine());
        Assert.Equal(expected, framework.IsUnmanagedChromiumEngine(isManagedBrowser: false));
        Assert.False(framework.IsUnmanagedChromiumEngine(isManagedBrowser: true));
    }

    [Theory]
    [InlineData(WindowFramework.Chromium, false, true)]
    [InlineData(WindowFramework.Electron, false, true)]
    [InlineData(WindowFramework.Cef, false, true)]
    [InlineData(WindowFramework.WebView2, false, false)]
    [InlineData(WindowFramework.Chromium, true, false)]
    public void WindowFrameworkExtensions_IsUnmanagedChromiumShell_DistinguishesWebView2(
        WindowFramework framework,
        bool isManaged,
        bool expected)
    {
        Assert.Equal(expected, framework.IsUnmanagedChromiumShell(isManaged));
    }

    [Theory]
    [InlineData("msedge.exe", true, true)]
    [InlineData("CHROME.EXE", true, true)]
    [InlineData("chrome", true, false)]
    [InlineData(@"C:\Program Files\Google\Chrome\Application\chrome.exe", true, true)]
    [InlineData("firefox.exe", true, false)]
    [InlineData("chromium.exe", false, true)]
    [InlineData("notepad.exe", false, false)]
    [InlineData("", false, false)]
    [InlineData(null, false, false)]
    public void BrowserCatalog_ClassifiesStandaloneAndManagedBrowsers(
        string? exeName,
        bool expectedStandalone,
        bool expectedManaged)
    {
        Assert.Equal(expectedStandalone, BrowserCatalog.IsStandaloneBrowserExe(exeName));
        Assert.Equal(expectedManaged, BrowserCatalog.IsManagedChromiumBrowserExe(exeName));
    }

    [Theory]
    [InlineData(IntegrityLevel.Unknown, IntegrityLevel.Medium, true)]
    [InlineData(IntegrityLevel.Medium, IntegrityLevel.Unknown, true)]
    [InlineData(IntegrityLevel.Unknown, IntegrityLevel.Unknown, true)]
    [InlineData(IntegrityLevel.High, IntegrityLevel.Medium, true)]
    [InlineData(IntegrityLevel.System, IntegrityLevel.High, true)]
    [InlineData(IntegrityLevel.Medium, IntegrityLevel.Medium, false)]
    [InlineData(IntegrityLevel.Low, IntegrityLevel.Medium, false)]
    public void SecurityPrimitives_IsIntegrityElevatedOrUnknown_IsFailClosed(
        IntegrityLevel target,
        IntegrityLevel current,
        bool expectedBlocked)
    {
        Assert.Equal(expectedBlocked, SecurityPrimitives.IsIntegrityElevatedOrUnknown(target, current));
    }

    [Theory]
    [InlineData("EDIT", 0x0020u, true)]
    [InlineData("WindowsForms10.EDIT.app.0", 0x50010020u, true)]
    [InlineData("EDIT", 0x50010000u, false)]
    [InlineData("BUTTON", 0x0020u, false)]
    [InlineData(null, 0x0020u, false)]
    public void SecurityPrimitives_IsEditLikePasswordControl_MatchesEditWithEsPassword(
        string? className,
        uint style,
        bool expected)
    {
        Assert.Equal(expected, SecurityPrimitives.IsEditLikePasswordControl(className, style));
    }

    [Fact]
    public void ExecutionTiers_ConstantsMatchPublicContract()
    {
        Assert.Equal("Tier1", ExecutionTiers.Tier1Short);
        Assert.Equal("Tier1-UIA", ExecutionTiers.Tier1Uia);
        Assert.Equal("Tier2-Win32Msg", ExecutionTiers.Tier2Win32Msg);
        Assert.Equal("Tier3-ChromiumCDP", ExecutionTiers.Tier3ChromiumCdp);
        Assert.Equal("Tier4-DirectFallback", ExecutionTiers.Tier4DirectFallback);
    }

    [Fact]
    public void PhantomWinEnvironment_ConstantsAndHelpersMatchCanonicalContract()
    {
        Assert.Equal(PhantomWinEnvironment.PolicyPathEnvVar, PolicyEngine.PolicyPathEnvVar);
        Assert.Equal(PhantomWinEnvironment.CapabilitiesPathEnvVar, AdmissionTable.CapabilitiesPathEnvVar);
        Assert.Equal(PhantomWinEnvironment.LearnedPathEnvVar, LearnedStore.LearnedPathEnvVar);
        Assert.Equal(PhantomWinEnvironment.LedgerDirEnvVar, OperationLedger.LedgerDirEnvVar);
        Assert.Equal(PhantomWinEnvironment.WorkerPathEnvVar, WorkerSupervisor.WorkerPathEnvVar);
        Assert.Equal(PhantomWinEnvironment.StrictSiblingWorkerEnvVar, WorkerSupervisor.StrictSiblingWorkerEnvVar);

        Assert.True(PhantomWinEnvironment.IsTruthyValue("1"));
        Assert.True(PhantomWinEnvironment.IsTruthyValue(" TRUE "));
        Assert.False(PhantomWinEnvironment.IsTruthyValue("0"));
        Assert.False(PhantomWinEnvironment.IsTruthyValue(null));

        string localPath = PhantomWinEnvironment.GetDefaultLocalAppDataPath("ledger");
        Assert.EndsWith(Path.Combine("PhantomWin", "ledger"), localPath, StringComparison.OrdinalIgnoreCase);

        string roamingPath = PhantomWinEnvironment.GetDefaultRoamingAppDataPath("policy.json");
        Assert.EndsWith(Path.Combine("PhantomWin", "policy.json"), roamingPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PhantomWinJsonOptions_CamelCaseEnumSerializesAndDeserializesEnumsCaseInsensitively()
    {
        var key = new AdmissionKey(WindowFramework.Wpf, "Button", ActionKind.Invoke, WindowVisualState.Visible);
        string compact = JsonSerializer.Serialize(key, PhantomWinJsonOptions.CamelCaseEnum);
        string indented = JsonSerializer.Serialize(key, PhantomWinJsonOptions.CamelCaseEnumIndented);

        Assert.DoesNotContain('\n', compact);
        Assert.Contains('\n', indented);
        Assert.Contains("\"framework\":\"Wpf\"", compact);

        Assert.True(PhantomWinJsonOptions.CamelCaseEnum.IsReadOnly);
        Assert.True(PhantomWinJsonOptions.CamelCaseEnumIndented.IsReadOnly);

        string[] browserCandidates = ExecutableTrustValidator.GetDefaultManagedBrowserCandidatePaths();
        Assert.NotEmpty(browserCandidates);
        Assert.All(browserCandidates, p => Assert.True(Path.IsPathFullyQualified(p), $"候选浏览器路径必须为完全限定路径: {p}"));

        AdmissionKey? restored = JsonSerializer.Deserialize<AdmissionKey>(compact.ToUpperInvariant(), PhantomWinJsonOptions.CamelCaseEnum);
        Assert.NotNull(restored);
        Assert.Equal(WindowFramework.Wpf, restored!.Framework);
        Assert.Equal(ActionKind.Invoke, restored.Action);
    }
}
