using System.Text.Json;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Geometry;
using PhantomWin.Policy;
using Xunit;
using Xunit.Abstractions;

namespace PhantomWin.Tests.E2E;

[Collection(E2ETestCollection.Name)]
public sealed class V2FlowAndBackgroundTests(ITestOutputHelper output)
{
    private static readonly PolicyRule DefaultBlockedWpfRule = new()
    {
        ExeName = "Fixture.Wpf.exe",
        Scope = AuthorizationScope.ReadWrite,
        AllowCapture = true,
        AllowBackgroundClick = false,
        AllowUnverified = false,
        Enabled = true,
        Priority = 100
    };

    private static PolicyRule BuildBackgroundClickWpfRule(params string[] confirmKeywords) => new()
    {
        ExeName = "Fixture.Wpf.exe",
        Scope = AuthorizationScope.ReadWrite,
        AllowCapture = true,
        AllowBackgroundClick = true,
        AllowUnverified = false,
        Enabled = true,
        Priority = 100,
        ConfirmKeywords = confirmKeywords
    };

    private static ScreenRect ReadElementBoundsByNameOrAid(JsonElement observeRoot, string matchText)
    {
        JsonElement elements = observeRoot.GetProperty("snapshot").GetProperty("elements");
        foreach (JsonElement el in elements.EnumerateArray())
        {
            if (!el.TryGetProperty("fingerprint", out JsonElement fp))
            {
                continue;
            }

            string? name = fp.TryGetProperty("name", out JsonElement n) ? n.GetString() : null;
            string? aid = fp.TryGetProperty("automationId", out JsonElement a) ? a.GetString() : null;
            if (string.Equals(name, matchText, StringComparison.Ordinal) ||
                string.Equals(aid, matchText, StringComparison.Ordinal))
            {
                JsonElement b = fp.GetProperty("bounds");
                return new ScreenRect(
                    b.GetProperty("left").GetInt32(),
                    b.GetProperty("top").GetInt32(),
                    b.GetProperty("right").GetInt32(),
                    b.GetProperty("bottom").GetInt32());
            }
        }

        throw new InvalidOperationException($"在 observe snapshot 中未找到目标元素 '{matchText}'。");
    }

    private static FramePx ComputeFrameCenter(JsonElement observeRoot, ScreenRect screenBounds)
    {
        JsonElement geoEl = observeRoot.GetProperty("geometry");
        JsonElement cropEl = geoEl.GetProperty("cropOrigin");
        JsonElement extEl = geoEl.GetProperty("extFrameBounds");

        int cropX = cropEl.GetProperty("x").GetInt32();
        int cropY = cropEl.GetProperty("y").GetInt32();
        int extLeft = extEl.GetProperty("left").GetInt32();
        int extTop = extEl.GetProperty("top").GetInt32();
        double scale = geoEl.TryGetProperty("scale", out JsonElement sEl) ? sEl.GetDouble() : 1.0;

        int centerScreenX = (screenBounds.Left + screenBounds.Right) / 2;
        int centerScreenY = (screenBounds.Top + screenBounds.Bottom) / 2;

        double frameX = ((centerScreenX - extLeft) * scale) - cropX;
        double frameY = ((centerScreenY - extTop) * scale) - cropY;
        return new FramePx((int)Math.Round(frameX), (int)Math.Round(frameY));
    }

    [Fact]
    [Trait("Category", "V2")]
    public async Task V201_ListWindowsIncludeProfile_AndHybridObserveFallback_WorkWhenMinimized()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(BuildBackgroundClickWpfRule());

        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync(
            "Wpf",
            "E2E-V201-MinimizedWpf",
            state: "minimized",
            ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        JsonElement listJson = await client.CallToolJsonAsync(
            "list_windows",
            new Dictionary<string, object?>
            {
                ["filter"] = "E2E-V201-MinimizedWpf",
                ["includeProfile"] = true
            },
            allowToolError: false,
            ct: cts.Token);

        JsonElement winItem = Assert.Single(listJson.GetProperty("windows").EnumerateArray());
        string windowRef = winItem.GetProperty("windowRef").GetString()!;
        Assert.Equal("Wpf", winItem.GetProperty("framework").GetString());
        Assert.Equal("ReadWrite", winItem.GetProperty("authorizedScope").GetString());
        Assert.True(winItem.GetProperty("allowCapture").GetBoolean());
        Assert.True(winItem.GetProperty("allowBackgroundClick").GetBoolean());
        Assert.Equal(0, winItem.GetProperty("learnedUnsafeCount").GetInt32());

        // 最小化窗口调用 observe(mode: "hybrid") 自动回退为 UIA 语义树，不应失败
        JsonElement hybridObs = await client.CallToolJsonAsync(
            "observe",
            new Dictionary<string, object?>
            {
                ["windowRef"] = windowRef,
                ["mode"] = "hybrid",
                ["query"] = "输入框"
            },
            allowToolError: false,
            ct: cts.Token);

        Assert.Equal("Ok", hybridObs.GetProperty("status").GetString());
        Assert.True(hybridObs.TryGetProperty("snapshot", out JsonElement snap) && snap.ValueKind == JsonValueKind.Object);
        Assert.True(snap.GetProperty("elements").GetArrayLength() > 0);
        output.WriteLine($"[V201] list_windows(includeProfile) + minimized hybrid observe 验证通过，elements={snap.GetProperty("elements").GetArrayLength()}。");
    }

    [Fact]
    [Trait("Category", "V2")]
    public async Task V202_RunFlow_ExecutesMultiStep_PausesAtConfirmToken_AndResumesCleanly()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe", confirmKeywords: ["删除"]));

        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync(
            "Wpf",
            "E2E-V202-FlowWpf",
            state: "minimized",
            ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-V202-FlowWpf", ct: cts.Token);

        string stepsJson = JsonSerializer.Serialize(new object[]
        {
            new { kind = "find_and_act", query = "输入框", controlType = "Edit", action = "SetText", value = "v2-flow" },
            new { kind = "find_and_act", query = "启用选项", controlType = "CheckBox", action = "Toggle", toggleState = true },
            new { kind = "find_and_act", query = "删除", controlType = "Button", action = "Invoke" }
        });

        JsonElement pauseRes = await client.CallToolJsonAsync(
            "run_flow",
            new Dictionary<string, object?>
            {
                ["windowRef"] = win.WindowRef,
                ["stepsJson"] = stepsJson
            },
            allowToolError: true,
            ct: cts.Token);

        Assert.Equal("Rejected", pauseRes.GetProperty("status").GetString());
        Assert.Equal("ERR_CONFIRMATION_REQUIRED", pauseRes.GetProperty("reason").GetString());
        Assert.Equal(2, pauseRes.GetProperty("completedSteps").GetInt32());
        Assert.Equal(2, pauseRes.GetProperty("stoppedAtStep").GetInt32());
        string? confirmToken = pauseRes.GetProperty("confirmToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(confirmToken));

        // 前两步 SetText / Toggle 已经真正落盘，而第 3 步“删除”尚未触发
        McpObserveResponse midTree = await client.ObserveAsync(win.WindowRef, mode: "tree", ct: cts.Token);
        Assert.Contains(midTree.Snapshot!.Elements, e => e.AutomationId == "TxtInput" && e.SafeValuePreview == "v2-flow");
        Assert.Contains(midTree.Snapshot.Elements, e => e.AutomationId == "TxtActionStatus" && e.Name == "action:ready");

        // 携一次性 confirmToken 续跑高危步骤
        string resumeStepsJson = JsonSerializer.Serialize(new object[]
        {
            new { kind = "find_and_act", query = "删除", controlType = "Button", action = "Invoke" }
        });
        JsonElement resumeRes = await client.CallToolJsonAsync(
            "run_flow",
            new Dictionary<string, object?>
            {
                ["windowRef"] = win.WindowRef,
                ["stepsJson"] = resumeStepsJson,
                ["confirmToken"] = confirmToken
            },
            allowToolError: false,
            ct: cts.Token);

        Assert.Equal("Ok", resumeRes.GetProperty("status").GetString());
        Assert.Equal(1, resumeRes.GetProperty("completedSteps").GetInt32());

        McpObserveResponse finalTree = await client.ObserveAsync(win.WindowRef, mode: "tree", ct: cts.Token);
        Assert.Contains(finalTree.Snapshot!.Elements, e => e.AutomationId == "TxtActionStatus" && e.Name == "action:deleted");
        output.WriteLine("[V202] run_flow 多步执行 + confirmToken 安全暂停与恢复验证通过。");
    }

    [Fact]
    [Trait("Category", "V2")]
    public async Task V203_AllowBackgroundClick_PolicyGateAndProfile_DefaultFalseRejects_HotReloadUpdatesProfile()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(DefaultBlockedWpfRule);

        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync(
            "Wpf",
            "E2E-V203-PolicyGateWpf",
            state: "minimized",
            ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-V203-PolicyGateWpf", ct: cts.Token);

        // 1. allowBackgroundClick=false 时画像字段为 false，WPF 坐标 Click 返回 ERR_UNSUPPORTED_BACKGROUND
        McpInspectProfileResponse beforeProfile = await client.InspectWindowProfileAsync(win.WindowRef, cts.Token);
        Assert.NotNull(beforeProfile.Profile);
        Assert.False(beforeProfile.RawJson!.Value.GetProperty("allowBackgroundClick").GetBoolean());

        McpActResponse blockedClick = await client.ActAsync(
            win.WindowRef,
            null,
            "Click",
            frameId: "dummy-frame",
            frameX: 50,
            frameY: 50,
            ct: cts.Token);
        Assert.Equal("Rejected", blockedClick.Envelope.Status);
        Assert.Equal("ERR_UNSUPPORTED_BACKGROUND", blockedClick.Envelope.Reason);
        Assert.False(blockedClick.Dispatched);

        // 2. 热更新开启 allowBackgroundClick=true 后，list_windows(includeProfile) 与 inspect_window_profile 立即生效且放行 Click 准入
        sandbox.WritePolicy(BuildBackgroundClickWpfRule());
        await Task.Delay(120, cts.Token);

        JsonElement listAfter = await client.CallToolJsonAsync(
            "list_windows",
            new Dictionary<string, object?>
            {
                ["filter"] = "E2E-V203-PolicyGateWpf",
                ["includeProfile"] = true
            },
            allowToolError: false,
            ct: cts.Token);
        JsonElement winItem = Assert.Single(listAfter.GetProperty("windows").EnumerateArray());
        Assert.True(winItem.GetProperty("allowBackgroundClick").GetBoolean());

        McpInspectProfileResponse afterProfile = await client.InspectWindowProfileAsync(win.WindowRef, cts.Token);
        Assert.NotNull(afterProfile.Profile);
        Assert.True(afterProfile.RawJson!.Value.GetProperty("allowBackgroundClick").GetBoolean());

        McpActResponse frameCheckAfterEnable = await client.ActAsync(
            win.WindowRef,
            null,
            "Click",
            frameId: "missing-frame",
            frameX: 50,
            frameY: 50,
            ct: cts.Token);
        Assert.Equal("Rejected", frameCheckAfterEnable.Envelope.Status);
        Assert.Equal("ERR_FRAME_STALE", frameCheckAfterEnable.Envelope.Reason);
        Assert.False(frameCheckAfterEnable.Dispatched);
        output.WriteLine("[V203] allowBackgroundClick 策略门禁开关、热更新画像生效与准入开放验证通过。");
    }

    [Fact]
    [Trait("Category", "V2")]
    [Trait("Category", "RequiresDefaultDesktop")]
    public async Task V204_AllowBackgroundClick_Interactive_WpfCoordinateClick_AndPasswordBlocked()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var sandbox = new E2ETestSandbox();
        Assert.True(
            sandbox.IsInteractiveDefaultDesktop,
            $"该用例要求在 WinSta0\\Default 真实交互桌面下执行，当前桌面='{sandbox.CurrentDesktopName}'。");

        // Sentinel 放在左上区域，Fixture.Wpf 放在右侧不重叠区域，保持 Sentinel 前景同时让 Wpf 处于 Trusted 可见状态
        sandbox.WritePolicy(DefaultBlockedWpfRule);

        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync(
            "Wpf",
            "E2E-V203-WpfBgClick",
            bounds: "580,100,760,520",
            ct: cts.Token);
        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync(
            "E2E-V203-Sentinel",
            bounds: "40,40,480,400",
            captureEvents: true,
            ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-V203-WpfBgClick", ct: cts.Token);

        // 1. allowBackgroundClick=false 时，WPF 坐标 Click 仍返回 ERR_UNSUPPORTED_BACKGROUND
        McpActResponse blockedClick = await client.ActAsync(
            win.WindowRef,
            null,
            "Click",
            frameId: "dummy-frame",
            frameX: 50,
            frameY: 50,
            ct: cts.Token);
        Assert.Equal("Rejected", blockedClick.Envelope.Status);
        Assert.Equal("ERR_UNSUPPORTED_BACKGROUND", blockedClick.Envelope.Reason);
        Assert.False(blockedClick.Dispatched);

        // 2. 热更新开启 allowBackgroundClick=true，验证 inspect_window_profile 字段反映更新
        sandbox.WritePolicy(BuildBackgroundClickWpfRule());
        await Task.Delay(120, cts.Token);

        McpInspectProfileResponse profile = await client.InspectWindowProfileAsync(win.WindowRef, cts.Token);
        Assert.NotNull(profile.Profile);
        Assert.True(profile.RawJson!.Value.GetProperty("allowBackgroundClick").GetBoolean());

        // 3. 通过 observe(mode: "hybrid") 同步拿取 Trusted 帧几何与控件边界
        JsonElement hybridObs = await client.CallToolJsonAsync(
            "observe",
            new Dictionary<string, object?>
            {
                ["windowRef"] = win.WindowRef,
                ["mode"] = "hybrid"
            },
            allowToolError: false,
            ct: cts.Token);

        Assert.Equal("Ok", hybridObs.GetProperty("status").GetString());
        Assert.Equal("Trusted", hybridObs.GetProperty("frameTrust").GetString());
        string frameId = hybridObs.GetProperty("frameId").GetString()!;

        ScreenRect pwdBounds = ReadElementBoundsByNameOrAid(hybridObs, "PwdInput");
        FramePx pwdFrame = ComputeFrameCenter(hybridObs, pwdBounds);
        McpActResponse pwdClick = await client.ActAsync(
            win.WindowRef,
            null,
            "Click",
            frameId: frameId,
            frameX: pwdFrame.X,
            frameY: pwdFrame.Y,
            ct: cts.Token);
        Assert.Equal("Rejected", pwdClick.Envelope.Status);
        Assert.Equal("ERR_SENSITIVE_TARGET", pwdClick.Envelope.Reason);
        Assert.False(pwdClick.Dispatched);

        ScreenRect delBounds = ReadElementBoundsByNameOrAid(hybridObs, "BtnDelete");
        FramePx delFrame = ComputeFrameCenter(hybridObs, delBounds);
        List<FixtureEventEntry> sentinelEventsBefore = sentinel.ReadEvents();

        McpActResponse delClick = await client.ActAsync(
            win.WindowRef,
            null,
            "Click",
            frameId: frameId,
            frameX: delFrame.X,
            frameY: delFrame.Y,
            ct: cts.Token);
        Assert.Equal("Ok", delClick.Envelope.Status);
        Assert.True(delClick.Dispatched);
        Assert.Equal("Tier2-Win32Msg", delClick.Tier);
        Assert.Equal("Clean", delClick.Guard);

        McpObserveResponse afterTree = await client.ObserveAsync(win.WindowRef, mode: "tree", ct: cts.Token);
        Assert.Contains(afterTree.Snapshot!.Elements, e => e.AutomationId == "TxtActionStatus" && e.Name == "action:deleted");

        List<FixtureEventEntry> sentinelEventsAfter = sentinel.ReadEvents();
        Assert.Equal(sentinelEventsBefore.Count, sentinelEventsAfter.Count);
        output.WriteLine($"[V203] allowBackgroundClick 开关隔离、密码框硬阻断及 WPF 真后台坐标点击全部验证通过 (tier={delClick.Tier}, guard={delClick.Guard})。");
    }
}
