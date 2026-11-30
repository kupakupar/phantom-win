using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using Xunit;

namespace PhantomWin.Tests.Unit;

public sealed class ContractsTests
{
    [Theory]
    [InlineData("s1:e1", 1, 1, "s1")]
    [InlineData("s12:e5", 12, 5, "s12")]
    [InlineData("s999:e1000", 999, 1000, "s999")]
    public void ElementRef_TryParse_AcceptsValidReferences(string raw, int expectedSeq, int expectedIdx, string expectedSnapshotId)
    {
        bool ok = ElementRef.TryParse(raw, out ElementRef parsed);

        Assert.True(ok);
        Assert.Equal(expectedSeq, parsed.SnapshotSeq);
        Assert.Equal(expectedIdx, parsed.Index);
        Assert.Equal(expectedSnapshotId, parsed.SnapshotId);
        Assert.Equal(raw, parsed.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("s0:e1")]
    [InlineData("s1:e0")]
    [InlineData("s-1:e1")]
    [InlineData("s1:e-1")]
    [InlineData("x1:e1")]
    [InlineData("s1:x1")]
    [InlineData("s1e1")]
    [InlineData("s:e1")]
    [InlineData("s1:e")]
    [InlineData("s1:e1:2")]
    [InlineData(" s1:e1")]
    [InlineData("s1:e1a")]
    [InlineData("s1a:e1")]
    public void ElementRef_TryParse_RejectsInvalidReferences(string? raw)
    {
        bool ok = ElementRef.TryParse(raw, out ElementRef parsed);

        Assert.False(ok);
        Assert.Equal(default, parsed);
    }

    [Fact]
    public void ErrorCode_ContainsExactly26ErrorValuesPlusNone()
    {
        ErrorCode[] all = Enum.GetValues<ErrorCode>();
        Assert.Equal(27, all.Length);
        Assert.Equal(27, all.Select(c => (int)c).Distinct().Count());
        Assert.Contains(ErrorCode.None, all);

        string[] expectedErrors =
        [
            "ERR_WINDOW_NOT_FOUND",
            "ERR_STALE_WINDOW",
            "ERR_STALE_TARGET",
            "ERR_AMBIGUOUS_TARGET",
            "ERR_PATTERN_UNAVAILABLE",
            "ERR_ELEMENT_DISABLED",
            "ERR_NOT_AUTHORIZED",
            "ERR_SENSITIVE_TARGET",
            "ERR_UIPI_ELEVATED",
            "ERR_OTHER_SESSION_OR_DESKTOP",
            "ERR_CONFIRMATION_REQUIRED",
            "ERR_UNVERIFIED_COMBINATION",
            "ERR_GUARD_BLOCKED",
            "ERR_WRITES_FROZEN",
            "ERR_UNSUPPORTED_BACKGROUND",
            "ERR_WINDOW_MINIMIZED",
            "ERR_CAPTURE_PROTECTED",
            "ERR_CAPTURE_TIMEOUT",
            "ERR_FRAME_STALE",
            "ERR_OCR_LANGUAGE_MISSING",
            "ERR_TARGET_HUNG",
            "ERR_TIMEOUT_NOT_DISPATCHED",
            "ERR_WORKER_RESTARTED",
            "ERR_POSTCONDITION_FAILED",
            "ERR_INVALID_ARGUMENT",
            "ERR_INTERNAL"
        ];

        Assert.Equal(26, expectedErrors.Length);
        string[] actualErrorNames = all.Where(c => c != ErrorCode.None).Select(c => c.ToString()).ToArray();
        Assert.Equal(26, actualErrorNames.Length);
        foreach (string expected in expectedErrors)
        {
            Assert.Contains(expected, actualErrorNames);
        }
    }

    [Fact]
    public void PhantomWinJsonContext_RoundTripsAllContractModels()
    {
        var windowRef = new WindowRef("w7-3fa1");
        var identity = new WindowIdentity(1, "Default", 4321, 638900000000000000L, 0x123456L, 2, 1, 9876, 0x654321L);
        var elementRef = new ElementRef(12, 5);
        var bounds = new ScreenRect(-1920, -120, -1860, -92);
        var fingerprint = new ElementFingerprint([42, 7], "Button", "btnSubmit", "发送", "root/panel/btn", 2, bounds);
        var observed = new ObservedElement(elementRef, fingerprint, true, false, false, [ActionKind.Invoke], null);
        var snapshot = new ElementSnapshotSummary("s12", 12, windowRef, 2, 3, DateTimeOffset.UnixEpoch, [observed], false, 15);
        var admissionKey = new AdmissionKey(WindowFramework.Wpf, "Button", ActionKind.Invoke, WindowVisualState.Occluded, "Fixture.Wpf.exe", "1.0.0");
        var admissionEntry = new AdmissionEntry(admissionKey, AdmissionState.Admitted, "probe", DateTimeOffset.UnixEpoch, "ok");
        var frameGeometry = new FrameGeometry(
            "f8",
            windowRef,
            4,
            new ScreenRect(-1920, -120, -1120, 480),
            new ScreenPx(-1913, -90),
            new PixelSize(800, 600),
            new FramePx(0, 0),
            1.0,
            144,
            96,
            DpiAwarenessKind.PerMonitorV2);

        var envelope = new OperationEnvelope(OperationStatus.Ok, ErrorCode.None, "op-1", windowRef, 2, 3);
        var guardEvent = new GuardEventRecord(1, DateTimeOffset.UnixEpoch, 123456, GuardEventKind.Heartbeat, 4321, 0x123456L, "Fixture.Wpf", 100, 200, 999, "ok");

        AssertRoundTrip(new IpcRequest("req-1", "op-1", IpcMethod.ObserveTree, 5000, "{}"), PhantomWinJsonContext.Default.IpcRequest);
        AssertRoundTrip(new IpcResponse("req-1", true, ErrorCode.None, null, true, "{}"), PhantomWinJsonContext.Default.IpcResponse);
        AssertRoundTrip(new ObserveTreePayload(windowRef is { } ? identity : identity, "发送", elementRef, "s11", 150, 12), PhantomWinJsonContext.Default.ObserveTreePayload);
        AssertRoundTrip(snapshot, PhantomWinJsonContext.Default.ElementSnapshotSummary);
        AssertRoundTrip(new ExecuteActionPayload(identity, elementRef, ActionKind.SetText, "你好😊", true, 10.5, 20.5, "text"), PhantomWinJsonContext.Default.ExecuteActionPayload);
        AssertRoundTrip(new ExecuteActionPayload(
            identity,
            default,
            ActionKind.Click,
            "val",
            null,
            null,
            null,
            null,
            FrameId: "f-8",
            GeometryVersion: 4,
            FrameGeometry: frameGeometry,
            FramePoint: new FramePx(120, 45),
            ScreenPoint: new ScreenPx(-1800, -75),
            AdapterHint: "win32msg",
            DeclaredFramework: WindowFramework.Win32Raw,
            TextMode: "wm_char"), PhantomWinJsonContext.Default.ExecuteActionPayload);
        AssertRoundTrip(new OperationResult(envelope, true, true, "Tier1", GuardVerdict.Clean, "matched", [observed]), PhantomWinJsonContext.Default.OperationResult);
        AssertRoundTrip(new WaitForPayload(identity, WaitConditionKind.ElementExists, "发送", "ok", 3000), PhantomWinJsonContext.Default.WaitForPayload);
        AssertRoundTrip(new CaptureFramePayload(
            identity,
            bounds,
            WindowRef: windowRef,
            KnownFramework: WindowFramework.Wpf,
            IsManagedBrowser: false,
            MaxImageEdge: 1280,
            EncodeImage: true,
            CompareBaselineHash: "sha256-prev",
            RoiCropInFrame: new ScreenRect(10, 20, 110, 120)), PhantomWinJsonContext.Default.CaptureFramePayload);
        AssertRoundTrip(new CaptureFrameResult(frameGeometry, BorderStatus.None, FrameTrust.Trusted, "AQID", "sha256-abc"), PhantomWinJsonContext.Default.CaptureFrameResult);
        AssertRoundTrip(new RunOcrPayload(
            identity,
            bounds,
            WindowRef: windowRef,
            KnownFramework: WindowFramework.Wpf,
            Query: "发送",
            LanguageTag: "zh-Hans",
            IncludeImage: true,
            MaxImageEdge: 1280,
            InteractiveOnly: true), PhantomWinJsonContext.Default.RunOcrPayload);
        var ocrLine = new OcrLinePayload("发送", "发 送", new FramePx(10, 12), new FramePx(60, 32), false);
        var ocrTarget = new OcrBoundTargetPayload(
            true,
            ErrorCode.None,
            string.Empty,
            null,
            "发送",
            new FramePx(10, 12),
            new FramePx(60, 32),
            bounds,
            new ScreenPx(35, 22),
            new ClientPx(35, 22),
            new TargetLogical(35, 22),
            observed);
        AssertRoundTrip(new RunOcrResult(
            frameGeometry,
            BorderStatus.None,
            FrameTrust.Trusted,
            "sha256-ocr",
            "AQID",
            "zh-Hans",
            "发送",
            false,
            1,
            false,
            0,
            [ocrLine],
            [ocrTarget],
            snapshot,
            ImageWidth: 640,
            ImageHeight: 480,
            ImageScale: 0.5), PhantomWinJsonContext.Default.RunOcrResult);
        AssertRoundTrip(new ObserveSomPayload(
            identity,
            bounds,
            WindowRef: windowRef,
            KnownFramework: WindowFramework.Cef,
            Query: "登录",
            MaxMarks: 60,
            MaxImageEdge: 1280), PhantomWinJsonContext.Default.ObserveSomPayload);
        var somMark = new SomMarkEntry(
            1,
            "uia",
            new ElementRef(1, 1),
            "Button",
            "登录",
            new FramePx(45, 25),
            new FramePx(10, 10),
            new FramePx(80, 40),
            bounds,
            [ActionKind.Invoke, ActionKind.Click]);
        AssertRoundTrip(new ObserveSomResult(
            frameGeometry,
            BorderStatus.None,
            FrameTrust.Trusted,
            "sha256-som",
            "AQID",
            640,
            480,
            0.5,
            [somMark],
            snapshot,
            false), PhantomWinJsonContext.Default.ObserveSomResult);
        AssertRoundTrip(new WindowProfile(windowRef, identity, "Fixture.Wpf.exe", @"C:\app\Fixture.Wpf.exe", "1.0.0", "Main", "HwndWrapper[1]", WindowFramework.Wpf, IntegrityLevel.Medium, 144, DpiAwarenessKind.PerMonitorV2, WindowVisualState.Occluded, false, AuthorizationScope.ReadWrite, true, false, [admissionKey], [], IsManagedBrowser: true), PhantomWinJsonContext.Default.WindowProfile);
        AssertRoundTrip(new WindowSummary(windowRef, "Fixture.Wpf.exe", "Main", WindowVisualState.Occluded, true, IsManagedBrowser: true), PhantomWinJsonContext.Default.WindowSummary);
        AssertRoundTrip(new List<WindowSummary> { new(windowRef, "Fixture.Wpf.exe", "Main", WindowVisualState.Occluded, true, IsManagedBrowser: false) }, PhantomWinJsonContext.Default.ListWindowSummary);
        AssertRoundTrip(guardEvent, PhantomWinJsonContext.Default.GuardEventRecord);
        AssertRoundTrip(new OperationLedgerEntry("op-1", LedgerState.Confirmed, envelope, true, true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, [guardEvent], false), PhantomWinJsonContext.Default.OperationLedgerEntry);

        var matrix = new CapabilityMatrixDocument(
            "1.0",
            new ProbeEnvironmentInfo("Windows 11", "26100.1", "x64", "10.0.404", "MockGPU", ["100%"], DateTimeOffset.UnixEpoch),
            [admissionEntry],
            [new ProbeResultEntry("P-10", "Negative", "PASS", "all detected", 12.5, new Dictionary<string, string> { ["bounce"] = "PASS" })]);

        AssertRoundTrip(matrix, PhantomWinJsonContext.Default.CapabilityMatrixDocument);

        AssertRoundTrip(new LaunchManagedPayload(
            ExecutablePath: @"C:\Browser\msedge.exe",
            InitialUrl: "http://127.0.0.1:8080/",
            AllowedOrigins: ["http://127.0.0.1:8080"],
            AllowedHostPatterns: ["127.0.0.1"],
            RequireSameOriginAsInitial: true,
            PreferPipe: true,
            FallbackToLoopbackPort: true,
            Headless: false,
            StartupTimeoutMs: 10000), PhantomWinJsonContext.Default.LaunchManagedPayload);
        AssertRoundTrip(new LaunchManagedResult(
            SessionId: "mb_1",
            BrowserPid: 12345,
            BrowserProcessStartTimeUtcTicks: 638900000000000000L,
            ProfileDirectory: @"C:\Temp\profile-1",
            TransportMode: "Pipe",
            LoopbackPort: null,
            MayAffectForeground: true,
            CountsAgainstZeroIntrusion: false,
            AllowedOrigins: ["http://127.0.0.1:8080"],
            AllowedHostPatterns: ["127.0.0.1"],
            InitialUrl: "http://127.0.0.1:8080/",
            Detail: "ok"), PhantomWinJsonContext.Default.LaunchManagedResult);
        AssertRoundTrip(new CloseManagedPayload("mb_1"), PhantomWinJsonContext.Default.CloseManagedPayload);
        AssertRoundTrip(new CloseManagedResult("mb_1", true, "closed"), PhantomWinJsonContext.Default.CloseManagedResult);
        AssertRoundTrip(new ManagedBrowserActionPayload(
            SessionId: "mb_1",
            Target: identity,
            Action: ActionKind.Click,
            TextValue: "hello",
            TextMode: "insertText",
            CssSelector: "#btn-submit",
            TargetUrl: "http://127.0.0.1:8080/sub",
            FrameGeometry: frameGeometry,
            FramePoint: new FramePx(120, 45),
            ScreenPoint: new ScreenPx(-1800, -75),
            ExpectCondition: "count:1",
            MainWindowHwnd: 0x123456L), PhantomWinJsonContext.Default.ManagedBrowserActionPayload);
    }

    private static void AssertRoundTrip<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        string json = JsonSerializer.Serialize(value, typeInfo);
        Assert.False(string.IsNullOrWhiteSpace(json));
        T? restored = JsonSerializer.Deserialize(json, typeInfo);
        Assert.NotNull(restored);
        string reserialized = JsonSerializer.Serialize(restored, typeInfo);
        Assert.Equal(json, reserialized);
    }

    [Fact]
    public void LegacyM1AndM2RawJsonPayloads_DeserializeCleanlyWithM3Defaults()
    {
        const string legacyExecuteJson = """
        {
          "target": {
            "sessionId": 1,
            "desktopName": "Default",
            "pid": 1200,
            "processStartTimeUtcTicks": 638800000000000000,
            "hwnd": 65536,
            "generation": 2,
            "hostEpoch": 1
          },
          "elementRef": { "snapshotSeq": 1, "index": 3 },
          "action": "Invoke",
          "expectCondition": "count:1"
        }
        """;

        ExecuteActionPayload? execRestored = JsonSerializer.Deserialize(legacyExecuteJson, PhantomWinJsonContext.Default.ExecuteActionPayload);
        Assert.NotNull(execRestored);
        Assert.Equal(ActionKind.Invoke, execRestored!.Action);
        Assert.Equal("count:1", execRestored.ExpectCondition);
        Assert.Equal(0L, execRestored.ExpectedControlHwnd);
        Assert.Null(execRestored.ExpectedControlClass);
        Assert.Null(execRestored.ExpectedControlLabel);

        const string legacyObserveJson = """
        {
          "target": {
            "sessionId": 1,
            "desktopName": "Default",
            "pid": 1200,
            "processStartTimeUtcTicks": 638800000000000000,
            "hwnd": 65536,
            "generation": 2,
            "hostEpoch": 1
          },
          "mode": "tree"
        }
        """;

        ObserveTreePayload? obsRestored = JsonSerializer.Deserialize(legacyObserveJson, PhantomWinJsonContext.Default.ObserveTreePayload);
        Assert.NotNull(obsRestored);
        Assert.Equal(65536L, obsRestored!.Target.Hwnd);

        const string legacyFrameGeoJson = """
        {
          "frameId": "f-m2-legacy",
          "windowRef": { "value": "w_9" },
          "geometryVersion": 3,
          "extFrameBounds": { "left": 10, "top": 20, "right": 410, "bottom": 320 },
          "clientOrigin": { "x": 18, "y": 51 },
          "contentSize": { "width": 400, "height": 300 },
          "cropOrigin": { "x": 0, "y": 0 },
          "scale": 1.0,
          "monitorDpi": 96,
          "systemDpi": 96,
          "targetAwareness": 3
        }
        """;

        FrameGeometry? geoRestored = JsonSerializer.Deserialize(legacyFrameGeoJson, PhantomWinJsonContext.Default.FrameGeometry);
        Assert.NotNull(geoRestored);
        Assert.Equal("f-m2-legacy", geoRestored!.FrameId);
        Assert.Equal(3L, geoRestored.GeometryVersion);

        const string legacyLaunchJson = """
        {
          "executablePath": "C:\\Browser\\msedge.exe",
          "allowedOrigins": ["http://127.0.0.1:8080"],
          "allowedHostPatterns": []
        }
        """;

        LaunchManagedPayload? launchRestored = JsonSerializer.Deserialize(legacyLaunchJson, PhantomWinJsonContext.Default.LaunchManagedPayload);
        Assert.NotNull(launchRestored);
        Assert.False(launchRestored!.FallbackToLoopbackPort);
        Assert.True(launchRestored.PreferPipe);

        // Round-3 P1-07: IpcResponse 携带 LatestGeometryVersion，旧负载反序列化默认归零
        var ipcWithGeo = new IpcResponse(
            RequestId: "req-geo-1",
            Success: false,
            Error: ErrorCode.ERR_FRAME_STALE,
            ErrorMessage: "stale geometry",
            Dispatched: false,
            PayloadJson: null,
            LatestGeometryVersion: 42L);
        string serializedIpc = JsonSerializer.Serialize(ipcWithGeo, PhantomWinJsonContext.Default.IpcResponse);
        IpcResponse? roundTripIpc = JsonSerializer.Deserialize(serializedIpc, PhantomWinJsonContext.Default.IpcResponse);
        Assert.NotNull(roundTripIpc);
        Assert.Equal(42L, roundTripIpc!.LatestGeometryVersion);

        const string legacyIpcJson = """
        {
          "requestId": "req-legacy",
          "success": true,
          "error": "None",
          "errorMessage": null,
          "dispatched": false,
          "payloadJson": "{}"
        }
        """;
        IpcResponse? legacyIpc = JsonSerializer.Deserialize(legacyIpcJson, PhantomWinJsonContext.Default.IpcResponse);
        Assert.NotNull(legacyIpc);
        Assert.Equal(0L, legacyIpc!.LatestGeometryVersion);
    }
}
