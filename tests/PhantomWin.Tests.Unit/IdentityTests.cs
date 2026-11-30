using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Identity;
using Windows.Win32.UI.HiDpi;
using Xunit;

namespace PhantomWin.Tests.Unit;

public sealed class IdentityTests
{
    [Fact]
    public void IsWindowValid_ReturnsFalseForZeroAndInvalidHandles()
    {
        Assert.False(WindowIdentityResolver.IsWindowValid(0));
        Assert.False(WindowIdentityResolver.IsWindowValid(-1));
        Assert.Null(WindowIdentityResolver.ResolveIdentity(0, hostEpoch: 1, generation: 1));
    }

    [Fact]
    public void GetIntegrityLevel_ReturnsKnownLevelForCurrentProcess()
    {
        IntegrityLevel level = WindowIdentityResolver.GetIntegrityLevel(Environment.ProcessId);
        Assert.NotEqual(IntegrityLevel.Unknown, level);
        Assert.Equal(IntegrityLevel.Unknown, WindowIdentityResolver.GetIntegrityLevel(0));
        Assert.Equal(IntegrityLevel.Unknown, WindowIdentityResolver.GetIntegrityLevel(-42));
    }

    [Theory]
    [InlineData(0x0000u, IntegrityLevel.Untrusted)]
    [InlineData(0x1000u, IntegrityLevel.Low)]
    [InlineData(0x2000u, IntegrityLevel.Medium)]
    [InlineData(0x2100u, IntegrityLevel.MediumPlus)]
    [InlineData(0x3000u, IntegrityLevel.High)]
    [InlineData(0x4000u, IntegrityLevel.System)]
    [InlineData(0x5000u, IntegrityLevel.Protected)]
    public void MapIntegrityRid_MapsAllStandardWindowsMandatoryLevels(uint rid, IntegrityLevel expected)
    {
        Assert.Equal(expected, WindowIdentityResolver.MapIntegrityRid(rid));
    }

    [Fact]
    public void ClassifyDpiAwareness_DistinguishesAllFourAwarenessModes()
    {
        Assert.Equal(DpiAwarenessKind.PerMonitorV2,
            DpiHelpers.ClassifyDpiAwareness(DPI_AWARENESS.DPI_AWARENESS_PER_MONITOR_AWARE, isPerMonitorV2: true));
        Assert.Equal(DpiAwarenessKind.PerMonitorV1,
            DpiHelpers.ClassifyDpiAwareness(DPI_AWARENESS.DPI_AWARENESS_PER_MONITOR_AWARE, isPerMonitorV2: false));
        Assert.Equal(DpiAwarenessKind.SystemAware,
            DpiHelpers.ClassifyDpiAwareness(DPI_AWARENESS.DPI_AWARENESS_SYSTEM_AWARE, isPerMonitorV2: false));
        Assert.Equal(DpiAwarenessKind.Unaware,
            DpiHelpers.ClassifyDpiAwareness(DPI_AWARENESS.DPI_AWARENESS_UNAWARE, isPerMonitorV2: false));
        Assert.Equal(DpiAwarenessKind.Unaware,
            DpiHelpers.ClassifyDpiAwareness(DPI_AWARENESS.DPI_AWARENESS_INVALID, isPerMonitorV2: false));
    }

    [Fact]
    public void ClassifyFramework_IdentifiesAllSupportedFrameworks()
    {
        var emptySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Assert.Equal(WindowFramework.WinUi3,
            WindowIdentityResolver.ClassifyFramework("WinUIDesktopWin32WindowClass", null, emptySet, emptySet, true));

        Assert.Equal(WindowFramework.Uwp,
            WindowIdentityResolver.ClassifyFramework("ApplicationFrameWindow", null, emptySet, emptySet, true));

        Assert.Equal(WindowFramework.Wpf,
            WindowIdentityResolver.ClassifyFramework("HwndWrapper[App;;1234]", null, emptySet, emptySet, true));

        Assert.Equal(WindowFramework.WinForms,
            WindowIdentityResolver.ClassifyFramework("WindowsForms10.Window.8.app.0.1", null, emptySet, emptySet, true));

        Assert.Equal(WindowFramework.WebView2,
            WindowIdentityResolver.ClassifyFramework(
                "Chrome_WidgetWin_1",
                @"C:\app\Host.exe",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "WebView2Loader.dll" },
                emptySet,
                true));

        Assert.Equal(WindowFramework.Electron,
            WindowIdentityResolver.ClassifyFramework(
                "Chrome_WidgetWin_1",
                @"C:\electron\electron.exe",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "user32.dll" },
                emptySet,
                true));

        Assert.Equal(WindowFramework.Chromium,
            WindowIdentityResolver.ClassifyFramework(
                "Chrome_WidgetWin_1",
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "chrome.dll" },
                emptySet,
                true));

        Assert.Equal(WindowFramework.Cef,
            WindowIdentityResolver.ClassifyFramework(
                "Qt5QWindowIcon",
                @"C:\Program Files\FeverGames\1.18.45.8\FeverGamesInstaller.exe",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "user32.dll", "Qt5Core.dll", "QCefView.dll", "libcef.dll" },
                new HashSet<string>(StringComparer.Ordinal) { "Chrome_WidgetWin_0" },
                true));

        Assert.Equal(WindowFramework.Chromium,
            WindowIdentityResolver.ClassifyFramework(
                "Chrome_WidgetWin_1",
                @"C:\temp\renamed_browser.exe",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "chrome.dll" },
                emptySet,
                true));

        // A-11 反例1：自定义顶层类 + Chrome_WidgetWin 子窗但无 libcef.dll 正面证据 -> 必须 fail-closed 判 Chromium
        Assert.Equal(WindowFramework.Chromium,
            WindowIdentityResolver.ClassifyFramework(
                "CustomShellBrowserFrame",
                @"C:\browsers\CustomShellBrowser.exe",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "user32.dll", "custom_blink.dll" },
                new HashSet<string>(StringComparer.Ordinal) { "Chrome_WidgetWin_0" },
                modulesEnumerated: true));

        // A-11 反例2：模块枚举失败时绝不可判 Cef，必须 fail-closed 回落 Chromium
        Assert.Equal(WindowFramework.Chromium,
            WindowIdentityResolver.ClassifyFramework(
                "Qt5QWindowIcon",
                @"C:\Program Files\FeverGames\FeverGamesInstaller.exe",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "libcef.dll" },
                new HashSet<string>(StringComparer.Ordinal) { "Chrome_WidgetWin_0" },
                modulesEnumerated: false));

        Assert.Equal(WindowFramework.Win32Raw,
            WindowIdentityResolver.ClassifyFramework(
                "PhantomWin_Fixture_Win32Raw",
                @"C:\app\Fixture.Win32Raw.exe",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "user32.dll", "comctl32.dll" },
                emptySet,
                true));

        Assert.Equal(WindowFramework.Unknown,
            WindowIdentityResolver.ClassifyFramework(
                "CustomUninspectedClass",
                null,
                emptySet,
                emptySet,
                modulesEnumerated: false));
    }

    [Fact]
    public void SystemDpiAndWindowEnumeration_SucceedWithoutThrowing()
    {
        int systemDpi = DpiHelpers.GetSystemDpi();
        Assert.True(systemDpi >= 96);

        IReadOnlyList<long> topLevel = WindowIdentityResolver.EnumerateTopLevelWindows();
        Assert.NotNull(topLevel);

        long validSample = topLevel.FirstOrDefault(WindowIdentityResolver.IsWindowValid);
        if (validSample != 0)
        {
            WindowIdentity? identity = WindowIdentityResolver.ResolveIdentity(validSample, hostEpoch: 1, generation: 1);
            Assert.NotNull(identity);
            Assert.True(identity.Pid > 0);
            Assert.Equal(validSample, identity.Hwnd);

            DpiInfo dpiInfo = WindowIdentityResolver.GetDpiInfo(validSample);
            Assert.True(dpiInfo.MonitorDpi >= 96);
            Assert.True(dpiInfo.SystemDpi >= 96);
        }
    }
}
