using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Identity;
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
}
