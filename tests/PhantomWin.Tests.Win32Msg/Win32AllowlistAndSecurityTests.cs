using System.Text.RegularExpressions;
using System.Xml.Linq;
using PhantomWin.Adapters.Win32Msg;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using Xunit;

namespace PhantomWin.Tests.Win32Msg;

public sealed class Win32AllowlistAndSecurityTests
{
    public static IEnumerable<object[]> NonWin32RawFrameworks()
    {
        yield return [WindowFramework.Unknown];
        yield return [WindowFramework.WinForms];
        yield return [WindowFramework.Wpf];
        yield return [WindowFramework.Uwp];
        yield return [WindowFramework.WinUi3];
        yield return [WindowFramework.Chromium];
        yield return [WindowFramework.Electron];
        yield return [WindowFramework.WebView2];
        yield return [WindowFramework.Canvas];
    }

    [Theory]
    [MemberData(nameof(NonWin32RawFrameworks))]
    public void AllowlistAndAllDispatchers_RejectAllNonWin32RawFrameworks_WithErrUnsupportedBackground(WindowFramework framework)
    {
        Win32AllowlistDecision decision = Win32MessageAllowlist.Validate(framework, controlHwnd: 0x12345);
        Assert.False(decision.Allowed);
        Assert.Equal(ErrorCode.ERR_UNSUPPORTED_BACKGROUND, decision.Error);

        var textSender = new TextMessageSender();
        Win32MessageDispatchResult textRes = textSender.SendText(framework, editHwnd: 0x12345, "test");
        Assert.False(textRes.Success);
        Assert.False(textRes.Dispatched);
        Assert.Equal(ErrorCode.ERR_UNSUPPORTED_BACKGROUND, textRes.Error);

        var btnSender = new ButtonAndCommandSender();
        Win32MessageDispatchResult btnRes = btnSender.ClickOrNotify(framework, buttonHwnd: 0x12345);
        Assert.False(btnRes.Success);
        Assert.False(btnRes.Dispatched);
        Assert.Equal(ErrorCode.ERR_UNSUPPORTED_BACKGROUND, btnRes.Error);

        var coordDispatcher = new CoordinateClickDispatcher();
        var dummyGeometry = new FrameGeometry(
            FrameId: "f1",
            WindowRef: new WindowRef("w1"),
            GeometryVersion: 1,
            ExtFrameBounds: new ScreenRect(-2400, -2400, -1880, -2000),
            ClientOrigin: new ScreenPx(-2392, -2369),
            ContentSize: new PixelSize(520, 400),
            CropOrigin: new FramePx(0, 0),
            Scale: 1.0,
            MonitorDpi: 96,
            SystemDpi: 96,
            TargetAwareness: DpiAwarenessKind.PerMonitorV2);

        Win32MessageDispatchResult coordRes = coordDispatcher.ClickAtFramePoint(
            framework,
            controlHwnd: 0x12345,
            dummyGeometry,
            expectedFrameId: "f1",
            expectedGeometryVersion: 1,
            new FramePx(50, 50));
        Assert.False(coordRes.Success);
        Assert.False(coordRes.Dispatched);
        Assert.Equal(ErrorCode.ERR_UNSUPPORTED_BACKGROUND, coordRes.Error);
    }

    [Theory]
    [InlineData("EDIT", true, Win32ControlKind.Edit)]
    [InlineData("Edit", true, Win32ControlKind.Edit)]
    [InlineData("BUTTON", true, Win32ControlKind.Button)]
    [InlineData("Button", true, Win32ControlKind.Button)]
    [InlineData("STATIC", false, default(Win32ControlKind))]
    [InlineData("COMBOBOX", false, default(Win32ControlKind))]
    [InlineData("LISTBOX", false, default(Win32ControlKind))]
    [InlineData("RichEditD2DPT", false, default(Win32ControlKind))]
    [InlineData("WindowsForms10.EDIT.app.0.141b42a_r8_ad1", false, default(Win32ControlKind))]
    [InlineData("HwndWrapper[Fixture.Wpf;;1234]", false, default(Win32ControlKind))]
    [InlineData("Chrome_WidgetWin_1", false, default(Win32ControlKind))]
    [InlineData("WinUIDesktopWin32WindowClass", false, default(Win32ControlKind))]
    [InlineData("ApplicationFrameWindow", false, default(Win32ControlKind))]
    [InlineData("", false, default(Win32ControlKind))]
    public void Allowlist_OnlyPermitsStandardEditAndButtonClasses(
        string className,
        bool expectedAllowed,
        Win32ControlKind expectedKind)
    {
        Assert.Equal(expectedAllowed, Win32MessageAllowlist.IsControlClassAllowed(className));
        bool parsed = Win32MessageAllowlist.TryClassifyControlClass(className, out Win32ControlKind actualKind);
        Assert.Equal(expectedAllowed, parsed);
        if (expectedAllowed)
        {
            Assert.Equal(expectedKind, actualKind);
        }
    }

    [Fact]
    public void StaticAudit_AdapterNativeMethodsAndAllSourceFiles_ContainZeroBannedApisOrPseudoFocusMessages()
    {
        string repoRoot = OffscreenWin32RawSession.FindRepoRoot();
        string adapterDir = Path.Combine(repoRoot, "src", "PhantomWin.Adapters.Win32Msg");
        Assert.True(Directory.Exists(adapterDir), $"找不到适配器目录: {adapterDir}");

        string nativeMethodsPath = Path.Combine(adapterDir, "NativeMethods.txt");
        Assert.True(File.Exists(nativeMethodsPath), $"缺少 NativeMethods.txt: {nativeMethodsPath}");

        string[] bannedTokens = BuildBannedTokenList();

        string nativeContent = File.ReadAllText(nativeMethodsPath);
        List<string> nativeViolations = FindBannedTokensInText(nativeContent, bannedTokens);
        Assert.True(nativeViolations.Count == 0,
            $"NativeMethods.txt 包含禁用符号: {string.Join(", ", nativeViolations)}");

        string[] csFiles = Directory.GetFiles(adapterDir, "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                        !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        Assert.NotEmpty(csFiles);

        foreach (string csFile in csFiles)
        {
            string source = File.ReadAllText(csFile);
            List<string> codeViolations = FindBannedTokensInText(source, bannedTokens);
            Assert.True(codeViolations.Count == 0,
                $"{Path.GetRelativePath(repoRoot, csFile)} 包含禁用符号: {string.Join(", ", codeViolations)}");
        }
    }

    [Fact]
    public void StaticAudit_DetectsInjectedBannedApisAndPseudoFocusMessages()
    {
        string[] bannedTokens = BuildBannedTokenList();
        string syntheticSample = string.Join(
            Environment.NewLine,
            string.Concat("Set", "ForegroundWindow"),
            string.Concat("Set", "Focus"),
            string.Concat("Attach", "ThreadInput"),
            string.Concat("Send", "Input"),
            string.Concat("Open", "Clipboard"),
            string.Concat("WM_", "ACTIVATE"),
            string.Concat("WM_", "SETFOCUS"));

        List<string> caught = FindBannedTokensInText(syntheticSample, bannedTokens);
        Assert.Equal(7, caught.Count);
    }

    [Fact]
    public void ArchitectureCompliance_AdapterProjectOnlyReferencesContractsCoreAndCsWin32WithoutVersion()
    {
        string repoRoot = OffscreenWin32RawSession.FindRepoRoot();
        string csprojPath = Path.Combine(repoRoot, "src", "PhantomWin.Adapters.Win32Msg", "PhantomWin.Adapters.Win32Msg.csproj");
        Assert.True(File.Exists(csprojPath));

        XDocument doc = XDocument.Load(csprojPath);
        string? tfm = doc.Descendants("TargetFramework").FirstOrDefault()?.Value.Trim();
        Assert.Equal("net10.0-windows10.0.26100.0", tfm);

        string[] projectRefs = doc.Descendants("ProjectReference")
            .Select(e => Path.GetFileNameWithoutExtension(e.Attribute("Include")?.Value?.Replace('\\', Path.DirectorySeparatorChar) ?? string.Empty))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Assert.Equal(["PhantomWin.Contracts", "PhantomWin.Core"], projectRefs);

        XElement[] pkgRefs = doc.Descendants("PackageReference").ToArray();
        Assert.Single(pkgRefs);
        Assert.Equal("Microsoft.Windows.CsWin32", pkgRefs[0].Attribute("Include")?.Value);
        Assert.Null(pkgRefs[0].Attribute("Version"));
        Assert.Null(pkgRefs[0].Element("Version"));
    }

    private static string[] BuildBannedTokenList() =>
    [
        string.Concat("Set", "ForegroundWindow"),
        string.Concat("Set", "Focus"),
        string.Concat("Set", "ActiveWindow"),
        string.Concat("Bring", "WindowToTop"),
        string.Concat("Switch", "ToThisWindow"),
        string.Concat("Attach", "ThreadInput"),
        string.Concat("Send", "Input"),
        string.Concat("Set", "CursorPos"),
        string.Concat("mouse", "_event"),
        string.Concat("keybd", "_event"),
        string.Concat("Open", "Clipboard"),
        string.Concat("Set", "ClipboardData"),
        string.Concat("Show", "Window"),
        string.Concat("Show", "WindowAsync"),
        string.Concat("Set", "WindowPos"),
        string.Concat("Set", "WindowLongPtr"),
        string.Concat("Set", "WindowLong"),
        string.Concat("WM_", "ACTIVATE"),
        string.Concat("WM_", "SETFOCUS"),
        string.Concat("Send", "Keys"),
        string.Concat("System.Windows.Forms.", "Clipboard"),
        string.Concat("System.Windows.", "Clipboard"),
        string.Concat("Cursor.", "Position"),
        string.Concat("Automation", "Element"),
        string.Concat("Window.", "Activate"),
        string.Concat("Form.", "Activate")
    ];

    private static List<string> FindBannedTokensInText(string text, IEnumerable<string> bannedTokens)
    {
        var hits = new List<string>();
        foreach (string token in bannedTokens)
        {
            string pattern = $@"(?<![A-Za-z0-9_]){Regex.Escape(token)}(?:A|W)?(?![A-Za-z0-9_])";
            if (Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase))
            {
                hits.Add(token);
            }
        }

        return hits;
    }
}
