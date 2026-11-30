using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using PhantomWin.Policy;
using Xunit;
using Xunit.Abstractions;

namespace PhantomWin.Tests.E2E;

[Collection(E2ETestCollection.Name)]
public sealed class M3AdapterTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "M3")]
    [Trait("Category", "ZeroIntrusion")]
    public async Task T301_Win32Raw_Occluded_Win32Msg_SetTextAndInvoke_WorksZeroIntrusion_While_UiaInvokeRejected()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Win32Raw.exe"));

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync(
            "E2E-T301-Sentinel",
            bounds: "60,60,960,720",
            captureEvents: true,
            ct: cts.Token);
        await using FixtureProcessSession win32 = await sandbox.StartFixtureAsync(
            "Win32Raw",
            "E2E-T301-Win32",
            bounds: "120,120,760,560",
            ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Win32Raw.exe", "E2E-T301-Win32", ct: cts.Token);

        await Task.Delay(300, cts.Token);
        int sentinelBefore = sentinel.ReadEvents().Count;

        McpObserveResponse obs1 = await client.ObserveAsync(win.WindowRef, mode: "tree", ct: cts.Token);
        Assert.Equal("Ok", obs1.Status);
        McpObservedElement edit = obs1.Snapshot!.RequireEditableInput();
        McpObservedElement submit = obs1.Snapshot.RequireByName("提交", "Button");

        // 1. M0 基线保留：默认 UIA 对 Occluded 态 Win32Raw Button Invoke 必须继续拒绝
        McpActResponse uiaRejected = await client.ActAsync(win.WindowRef, submit.Ref, "Invoke", ct: cts.Token);
        Assert.Equal("Rejected", uiaRejected.Envelope.Status);
        Assert.Equal("ERR_UNSUPPORTED_BACKGROUND", uiaRejected.Envelope.Reason);
        Assert.False(uiaRejected.Dispatched);

        // 2. Win32Msg EM_REPLACESEL SetText（含中文 + Emoji + 代理对）
        const string replaceText = "Win32Msg-中文🚀𠮷";
        McpActResponse set1 = await client.ActAsync(
            win.WindowRef,
            edit.Ref,
            "SetText",
            value: replaceText,
            adapter: "win32msg",
            textMode: "em_replacesel",
            ct: cts.Token);
        Assert.Equal("Ok", set1.Envelope.Status);
        Assert.True(set1.Confirmed);
        Assert.Equal("Tier2-Win32Msg", set1.Tier);
        Assert.Equal("Clean", set1.Guard);

        McpObserveResponse obs2 = await client.ObserveAsync(win.WindowRef, mode: "tree", ct: cts.Token);
        Assert.Equal(replaceText, obs2.Snapshot!.RequireEditableInput().SafeValuePreview);

        // 3. Win32Msg WM_CHAR SetText
        const string wmCharText = "WmChar-汉字🎯";
        McpObservedElement edit2 = obs2.Snapshot.RequireEditableInput();
        McpActResponse set2 = await client.ActAsync(
            win.WindowRef,
            edit2.Ref,
            "SetText",
            value: wmCharText,
            adapter: "win32msg",
            textMode: "wm_char",
            ct: cts.Token);
        Assert.Equal("Ok", set2.Envelope.Status);
        Assert.True(set2.Confirmed);
        Assert.Equal("Tier2-Win32Msg", set2.Tier);
        Assert.Equal("Clean", set2.Guard);

        McpObserveResponse obs3 = await client.ObserveAsync(win.WindowRef, mode: "tree", ct: cts.Token);
        Assert.Equal(wmCharText, obs3.Snapshot!.RequireEditableInput().SafeValuePreview);

        // P2-05: Win32Msg SetText + 命中 expect（验证跨进程 WM_GETTEXT 回读确认）
        McpObservedElement edit3 = obs3.Snapshot.RequireEditableInput();
        McpActResponse expectReadbackHit = await client.ActAsync(
            win.WindowRef,
            edit3.Ref,
            "SetText",
            value: "ReadbackCheck-99",
            expect: "ReadbackCheck",
            adapter: "win32msg",
            textMode: "em_replacesel",
            ct: cts.Token);
        Assert.Equal("Ok", expectReadbackHit.Envelope.Status);
        Assert.True(expectReadbackHit.Confirmed);
        Assert.Equal("Tier2-Win32Msg", expectReadbackHit.Tier);
        Assert.Equal("Clean", expectReadbackHit.Guard);

        // 每次写操作会令 Worker 快照失效，因此提交按钮引用必须在最新 Observe 快照中重新获取
        McpObserveResponse obsAfterReadback = await client.ObserveAsync(win.WindowRef, mode: "tree", ct: cts.Token);
        Assert.Equal("ReadbackCheck-99", obsAfterReadback.Snapshot!.RequireEditableInput().SafeValuePreview);

        // 4. Win32Msg Invoke 提交（含高危确认令牌流程 + count:0 -> count:1）
        McpObservedElement submit3 = obsAfterReadback.Snapshot.RequireByName("提交", "Button");
        McpActResponse prompt = await client.ActAsync(
            win.WindowRef,
            submit3.Ref,
            "Invoke",
            expect: "count:1",
            adapter: "win32msg",
            ct: cts.Token);
        Assert.Equal("Rejected", prompt.Envelope.Status);
        Assert.Equal("ERR_CONFIRMATION_REQUIRED", prompt.Envelope.Reason);
        Assert.Equal("Tier2-Win32Msg", prompt.Tier);
        Assert.False(prompt.Dispatched);
        Assert.False(string.IsNullOrWhiteSpace(prompt.ConfirmToken));

        McpActResponse invokeOk = await client.ActAsync(
            win.WindowRef,
            submit3.Ref,
            "Invoke",
            expect: "count:1",
            confirmToken: prompt.ConfirmToken,
            adapter: "win32msg",
            ct: cts.Token);
        Assert.True(
            string.Equals("Ok", invokeOk.Envelope.Status, StringComparison.Ordinal),
            $"预期 Ok，实际={invokeOk.Envelope.Status}, reason={invokeOk.Envelope.Reason}, dispatched={invokeOk.Dispatched}, post={invokeOk.Postcondition}");
        Assert.True(invokeOk.Confirmed);
        Assert.Equal("Tier2-Win32Msg", invokeOk.Tier);
        Assert.Equal("Clean", invokeOk.Guard);

        McpObserveResponse obs4 = await client.ObserveAsync(win.WindowRef, mode: "tree", ct: cts.Token);
        Assert.NotNull(obs4.Snapshot!.Elements.FirstOrDefault(e => e.Name.Contains("count:1", StringComparison.Ordinal)));

        // P2-04: Win32Msg SetText 未命中 expect 时必须标记为 UnknownOutcome / ERR_POSTCONDITION_FAILED
        McpObservedElement edit4 = obs4.Snapshot.RequireEditableInput();
        McpActResponse expectMiss = await client.ActAsync(
            win.WindowRef,
            edit4.Ref,
            "SetText",
            value: wmCharText,
            expect: "NEVER-WIN32-MATCH",
            adapter: "win32msg",
            textMode: "em_replacesel",
            ct: cts.Token);
        Assert.True(
            string.Equals("UnknownOutcome", expectMiss.Envelope.Status, StringComparison.Ordinal),
            $"预期 UnknownOutcome，实际={expectMiss.Envelope.Status}, reason={expectMiss.Envelope.Reason}, dispatched={expectMiss.Dispatched}, post={expectMiss.Postcondition}");
        Assert.Equal("ERR_POSTCONDITION_FAILED", expectMiss.Envelope.Reason);
        Assert.True(expectMiss.Dispatched);
        Assert.False(expectMiss.Confirmed);
        Assert.DoesNotContain("0x", expectMiss.Postcondition ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // 5. 2.2s Guard 尾窗与 Sentinel 零前景侵入复核
        await Task.Delay(2200, cts.Token);
        foreach (string opId in new[] { set1.Envelope.OperationId, set2.Envelope.OperationId, invokeOk.Envelope.OperationId })
        {
            McpOperationStatusResponse status = await client.OperationStatusAsync(opId, cts.Token);
            Assert.False(status.GlobalFrozen);
            Assert.DoesNotContain(
                status.LateGuardEvents,
                e => e.Kind is "ForegroundChanged" or "FocusChanged" or "ClipboardUpdated" or "SentinelDeactivated");
        }

        int sentinelDelta = sentinel.ReadEvents().Count - sentinelBefore;
        Assert.Equal(0, sentinelDelta);
        output.WriteLine($"[T301] Win32Msg SetText/Invoke 通过，SentinelDelta={sentinelDelta}");
    }

    [Fact]
    [Trait("Category", "M3")]
    public async Task T302_Win32Msg_RejectsNonWin32RawFrameworks_And_EnforcesFrameCacheRules()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(
            E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe", allowUnverified: true),
            E2ETestSandbox.AllowReadWrite("Fixture.Win32Raw.exe", allowUnverified: true));

        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T302-Wpf", ct: cts.Token);
        await using FixtureProcessSession win32 = await sandbox.StartFixtureAsync("Win32Raw", "E2E-T302-Win32", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary wpfWin = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T302-Wpf", ct: cts.Token);
        McpWindowSummary win32Win = await client.WaitForWindowAsync("Fixture.Win32Raw.exe", "E2E-T302-Win32", ct: cts.Token);

        McpObserveResponse wpfObs = await client.ObserveAsync(wpfWin.WindowRef, mode: "tree", ct: cts.Token);
        McpObservedElement wpfBtn = wpfObs.Snapshot!.RequireByName("提交", "Button");

        // WPF 显式指定 adapter=win32msg 或 Click -> 明确拒绝 ERR_UNSUPPORTED_BACKGROUND
        McpActResponse wpfMsg = await client.ActAsync(wpfWin.WindowRef, wpfBtn.Ref, "Invoke", adapter: "win32msg", ct: cts.Token);
        Assert.Equal("Rejected", wpfMsg.Envelope.Status);
        Assert.Equal("ERR_UNSUPPORTED_BACKGROUND", wpfMsg.Envelope.Reason);
        Assert.False(wpfMsg.Dispatched);
        Assert.Equal("Tier2-Win32Msg", wpfMsg.Tier);

        McpActResponse wpfClick = await client.ActAsync(
            wpfWin.WindowRef,
            null,
            "Click",
            frameId: "missing-frame",
            frameX: 20,
            frameY: 20,
            ct: cts.Token);
        Assert.Equal("Rejected", wpfClick.Envelope.Status);
        Assert.Equal("ERR_UNSUPPORTED_BACKGROUND", wpfClick.Envelope.Reason);
        Assert.False(wpfClick.Dispatched);

        // Win32Raw 无有效 frameId 执行 Click -> ERR_FRAME_STALE (Dispatched=false)
        McpActResponse noFrame = await client.ActAsync(
            win32Win.WindowRef,
            null,
            "Click",
            frameId: null,
            frameX: 40,
            frameY: 30,
            ct: cts.Token);
        Assert.Equal("Rejected", noFrame.Envelope.Status);
        Assert.Equal("ERR_FRAME_STALE", noFrame.Envelope.Reason);
        Assert.False(noFrame.Dispatched);

        McpActResponse bogusFrame = await client.ActAsync(
            win32Win.WindowRef,
            null,
            "Click",
            frameId: "frame_nonexistent_999",
            frameX: 40,
            frameY: 30,
            ct: cts.Token);
        Assert.Equal("Rejected", bogusFrame.Envelope.Status);
        Assert.Equal("ERR_FRAME_STALE", bogusFrame.Envelope.Reason);
        Assert.False(bogusFrame.Dispatched);

        // 非托管桌面窗口强制走 adapter=cdp -> ERR_NOT_AUTHORIZED
        McpActResponse nonManagedCdp = await client.ActAsync(
            win32Win.WindowRef,
            null,
            "Click",
            adapter: "cdp",
            cssSelector: "#submit",
            ct: cts.Token);
        Assert.Equal("Rejected", nonManagedCdp.Envelope.Status);
        Assert.Equal("ERR_NOT_AUTHORIZED", nonManagedCdp.Envelope.Reason);
        Assert.False(nonManagedCdp.Dispatched);
        Assert.Equal("Tier3-ChromiumCDP", nonManagedCdp.Tier);

        output.WriteLine("[T302] 非 Win32Raw 拒收、frameId 失效拦截与非受管 CDP 拦截全部验证通过。");
    }

    [Fact]
    [Trait("Category", "M3")]
    [Trait("Category", "RequiresDefaultDesktop")]
    public async Task T303_Interactive_Win32Raw_ObserveImage_CoordinateClick_ZeroIntrusion()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var sandbox = new E2ETestSandbox();
        Assert.True(
            sandbox.IsInteractiveDefaultDesktop,
            $"该用例要求在 WinSta0\\Default 真实交互桌面下执行，当前桌面='{sandbox.CurrentDesktopName}'。");

        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Win32Raw.exe", allowCapture: true));

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync(
            "E2E-T303-Sentinel",
            bounds: "60,60,960,720",
            captureEvents: true,
            ct: cts.Token);
        await using FixtureProcessSession win32 = await sandbox.StartFixtureAsync(
            "Win32Raw",
            "E2E-T303-Win32",
            bounds: "120,120,760,560",
            ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Win32Raw.exe", "E2E-T303-Win32", ct: cts.Token);
        await Task.Delay(300, cts.Token);
        int sentinelBefore = sentinel.ReadEvents().Count;

        McpObserveResponse imgObs = await client.ObserveAsync(win.WindowRef, mode: "image", ct: cts.Token);
        Assert.Equal("Ok", imgObs.Status);
        Assert.Equal("Trusted", imgObs.FrameTrust);
        Assert.False(string.IsNullOrWhiteSpace(imgObs.FrameId));

        // 依据捕获帧几何与标准 Win32Raw 96DPI 布局 (提交按钮 20,20,110,34; 删除按钮 290,20,110,34) 换算精确 FramePx
        (double submitX, double submitY) = ClientRectCenterToFramePx(imgObs.RawJson, 20, 20, 110, 34);
        (double deleteX, double deleteY) = ClientRectCenterToFramePx(imgObs.RawJson, 290, 20, 110, 34);

        // 1. 坐标 Click 提交按钮：首次需确认令牌，二次确认后递增 count:0 -> count:1
        McpActResponse submitPrompt = await client.ActAsync(
            win.WindowRef,
            null,
            "Click",
            frameId: imgObs.FrameId,
            frameX: submitX,
            frameY: submitY,
            ct: cts.Token);
        Assert.Equal("Rejected", submitPrompt.Envelope.Status);
        Assert.Equal("ERR_CONFIRMATION_REQUIRED", submitPrompt.Envelope.Reason);
        Assert.Equal("Tier2-Win32Msg", submitPrompt.Tier);
        Assert.False(string.IsNullOrWhiteSpace(submitPrompt.ConfirmToken));

        McpActResponse submitOk = await client.ActAsync(
            win.WindowRef,
            null,
            "Click",
            confirmToken: submitPrompt.ConfirmToken,
            frameId: imgObs.FrameId,
            frameX: submitX,
            frameY: submitY,
            ct: cts.Token);
        Assert.Equal("Ok", submitOk.Envelope.Status);
        Assert.True(submitOk.Confirmed);
        Assert.Equal("Tier2-Win32Msg", submitOk.Tier);
        Assert.Equal("Clean", submitOk.Guard);

        // 2. 坐标 Click 删除按钮：同样触发高危确认 -> 确认后写入 action:delete-clicked
        McpActResponse delPrompt = await client.ActAsync(
            win.WindowRef,
            null,
            "Click",
            frameId: imgObs.FrameId,
            frameX: deleteX,
            frameY: deleteY,
            ct: cts.Token);
        Assert.Equal("ERR_CONFIRMATION_REQUIRED", delPrompt.Envelope.Reason);

        McpActResponse delOk = await client.ActAsync(
            win.WindowRef,
            null,
            "Click",
            confirmToken: delPrompt.ConfirmToken,
            frameId: imgObs.FrameId,
            frameX: deleteX,
            frameY: deleteY,
            ct: cts.Token);
        Assert.Equal("Ok", delOk.Envelope.Status);
        Assert.True(delOk.Confirmed);
        Assert.Equal("Clean", delOk.Guard);

        McpObserveResponse treeAfter = await client.ObserveAsync(win.WindowRef, mode: "tree", ct: cts.Token);
        Assert.NotNull(treeAfter.Snapshot!.Elements.FirstOrDefault(e => e.Name.Contains("count:1", StringComparison.Ordinal)));
        Assert.NotNull(treeAfter.Snapshot.Elements.FirstOrDefault(e => e.Name.Contains("action:delete-clicked", StringComparison.Ordinal)));

        await Task.Delay(2200, cts.Token);
        int sentinelDelta = sentinel.ReadEvents().Count - sentinelBefore;
        Assert.Equal(0, sentinelDelta);

        output.WriteLine($"[T303] WGC frameId={imgObs.FrameId} 坐标 Click 验证通过 (SentinelDelta={sentinelDelta})。");
    }

    [Fact]
    [Trait("Category", "M3")]
    public async Task T304_LaunchManaged_PolicyDenyEmptyAllowlistFreeze_BlocksNonAuthorizedRequests()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var sandbox = new E2ETestSandbox();

        await using FixtureProcessSession win32 = await sandbox.StartFixtureAsync(
            "Win32Raw",
            "E2E-T304-FocusBounce",
            state: "minimized",
            behavior: "focus-bounce",
            ct: cts.Token);

        // 1. 空策略 Default-Deny 必须拦截 launch_managed
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);
        McpLaunchManagedResponse emptyDenied = await client.LaunchManagedAsync(
            mode: "launch",
            allowedOrigins: ["http://127.0.0.1:18080"],
            ct: cts.Token);
        Assert.Equal("Rejected", emptyDenied.Status);
        Assert.Equal("ERR_NOT_AUTHORIZED", emptyDenied.Reason);
        Assert.False(emptyDenied.Dispatched);

        // 2. ReadOnly 授权不得允许启动托管浏览器
        sandbox.WritePolicy(
            E2ETestSandbox.AllowReadOnly("msedge.exe"),
            E2ETestSandbox.AllowReadOnly("chrome.exe"));
        await Task.Delay(120, cts.Token);

        McpLaunchManagedResponse readOnlyDenied = await client.LaunchManagedAsync(
            mode: "launch",
            allowedOrigins: ["http://127.0.0.1:18080"],
            ct: cts.Token);
        Assert.Equal("Rejected", readOnlyDenied.Status);
        Assert.Equal("ERR_NOT_AUTHORIZED", readOnlyDenied.Reason);
        Assert.False(readOnlyDenied.Dispatched);

        // 3. ReadWrite + 空白名单必须拒绝 ERR_NOT_AUTHORIZED
        sandbox.WritePolicy(
            E2ETestSandbox.AllowReadWrite("msedge.exe"),
            E2ETestSandbox.AllowReadWrite("chrome.exe"),
            E2ETestSandbox.AllowReadWrite("Fixture.Win32Raw.exe", allowUnverified: true));
        await Task.Delay(120, cts.Token);

        McpLaunchManagedResponse emptyAllowlist = await client.LaunchManagedAsync(
            mode: "launch",
            allowedOrigins: [],
            allowedHostPatterns: [],
            ct: cts.Token);
        Assert.Equal("Rejected", emptyAllowlist.Status);
        Assert.Equal("ERR_NOT_AUTHORIZED", emptyAllowlist.Reason);

        // 4. 在 3 个独立 Win32Raw 窗口上触发三次跨窗入侵以达成全局冻结（DefaultGlobalAnomalyThreshold = 3），随后验证 launch_managed 返回 ERR_WRITES_FROZEN
        await using FixtureProcessSession win32B = await sandbox.StartFixtureAsync(
            "Win32Raw",
            "E2E-T304-FocusBounce-B",
            state: "minimized",
            behavior: "focus-bounce",
            ct: cts.Token);
        await using FixtureProcessSession win32C = await sandbox.StartFixtureAsync(
            "Win32Raw",
            "E2E-T304-FocusBounce-C",
            state: "minimized",
            behavior: "focus-bounce",
            ct: cts.Token);

        string? lastBounceOpId = null;
        foreach (string title in new[] { "E2E-T304-FocusBounce", "E2E-T304-FocusBounce-B", "E2E-T304-FocusBounce-C" })
        {
            McpWindowSummary w = await client.WaitForWindowAsync("Fixture.Win32Raw.exe", title, ct: cts.Token);
            McpObserveResponse obs = await client.ObserveAsync(w.WindowRef, mode: "tree", ct: cts.Token);
            McpObservedElement submit = obs.Snapshot!.RequireByName("提交", "Button");

            McpActResponse prompt = await client.ActAsync(w.WindowRef, submit.Ref, "Invoke", ct: cts.Token);
            if (prompt.Envelope.Reason == "ERR_WRITES_FROZEN")
            {
                lastBounceOpId = prompt.Envelope.OperationId;
                break;
            }

            McpActResponse actRes = await client.ActAsync(
                w.WindowRef,
                submit.Ref,
                "Invoke",
                confirmToken: prompt.ConfirmToken,
                ct: cts.Token);
            lastBounceOpId = actRes.Envelope.OperationId;
            await Task.Delay(250, cts.Token);
        }

        bool isGlobalFrozen = false;
        if (!string.IsNullOrEmpty(lastBounceOpId))
        {
            McpOperationStatusResponse st = await client.OperationStatusAsync(lastBounceOpId, cts.Token);
            isGlobalFrozen = st.GlobalFrozen;
        }

        if (sandbox.IsInteractiveDefaultDesktop)
        {
            Assert.True(isGlobalFrozen);
        }

        if (isGlobalFrozen)
        {
            McpLaunchManagedResponse frozenLaunch = await client.LaunchManagedAsync(
                mode: "launch",
                allowedOrigins: ["http://127.0.0.1:18080"],
                ct: cts.Token);
            Assert.Equal("Rejected", frozenLaunch.Status);
            Assert.Equal("ERR_WRITES_FROZEN", frozenLaunch.Reason);
            Assert.False(frozenLaunch.Dispatched);
        }

        output.WriteLine($"[T304] 策略拒绝、空白名单拦截与全局熔断联动测试完成 (globalFrozen={isGlobalFrozen}, desktop={sandbox.CurrentDesktopName})。");
    }

    [Fact]
    [Trait("Category", "M3")]
    [Trait("Category", "MayAffectForeground")]
    public async Task T305_Interactive_LaunchManaged_CdpFullFlow_AllowlistBlock_WorkerKillResilience_And_ZeroOrphans()
    {
        string browserPath = ResolveAvailableChromiumExecutable();
        string browserExeName = Path.GetFileName(browserPath);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var sandbox = new E2ETestSandbox();
        await using var blockedServer = new LoopbackCdpSiteServer("BlockedCdpSite");
        await using var allowedServer = new LoopbackCdpSiteServer("AllowedCdpSite", blockedServer.IndexUrl);

        sandbox.WritePolicy(
            E2ETestSandbox.AllowReadWrite(browserExeName, allowCapture: true),
            E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe"));

        HashSet<int> workersBeforeHost = E2ETestSandbox.SnapshotWorkerPids();
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T305-Wpf", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary wpfWin = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T305-Wpf", ct: cts.Token);

        // 1. launch_managed 启动隔离受管浏览器
        McpLaunchManagedResponse launch = await client.LaunchManagedAsync(
            mode: "launch",
            initialUrl: allowedServer.IndexUrl,
            allowedOrigins: [allowedServer.Origin],
            requireSameOriginAsInitial: true,
            executablePath: browserPath,
            preferPipe: true,
            fallbackToLoopbackPort: true,
            headless: false,
            timeoutMs: 20000,
            ct: cts.Token);

        Assert.Equal("Ok", launch.Status);
        Assert.Equal("None", launch.Reason);
        Assert.True(launch.Dispatched);
        Assert.True(launch.MayAffectForeground);
        Assert.False(launch.CountsAgainstZeroIntrusion);
        Assert.False(string.IsNullOrWhiteSpace(launch.SessionId));
        Assert.False(string.IsNullOrWhiteSpace(launch.WindowRef));
        Assert.Null(launch.LoopbackPort);
        Assert.DoesNotContain("\"hwnd\"", launch.RawJson.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ws://", launch.RawJson.GetRawText(), StringComparison.OrdinalIgnoreCase);

        string browserRef = launch.WindowRef!;
        string sessionId = launch.SessionId!;

        try
        {
            // 2. list_windows 与 inspect_window_profile 确认受管标识与 HWND 零泄漏
            McpListWindowsResponse winList = await client.ListWindowsAsync(ct: cts.Token);
            McpWindowSummary? listedBrowser = winList.Windows.FirstOrDefault(w => w.WindowRef == browserRef);
            Assert.NotNull(listedBrowser);
            Assert.True(listedBrowser!.IsManagedBrowser);

            McpInspectProfileResponse profile = await client.InspectWindowProfileAsync(browserRef, cts.Token);
            Assert.NotNull(profile.Profile);
            Assert.True(profile.Profile!.IsManagedBrowser);

            // Round-3 P1-A: 混合定位参数必须在 Host 预检阶段拦截 ERR_INVALID_ARGUMENT 且 Dispatched=false
            McpActResponse mixedUrlSelector = await client.ActAsync(
                browserRef,
                null,
                "Invoke",
                adapter: "cdp",
                targetUrl: allowedServer.IndexUrl,
                cssSelector: "#submit-btn",
                ct: cts.Token);
            Assert.Equal("Rejected", mixedUrlSelector.Envelope.Status);
            Assert.Equal("ERR_INVALID_ARGUMENT", mixedUrlSelector.Envelope.Reason);
            Assert.False(mixedUrlSelector.Dispatched);

            McpActResponse mixedSelectorFrame = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#submit-btn",
                frameId: "f-mixed",
                frameX: 10,
                frameY: 10,
                ct: cts.Token);
            Assert.Equal("Rejected", mixedSelectorFrame.Envelope.Status);
            Assert.Equal("ERR_INVALID_ARGUMENT", mixedSelectorFrame.Envelope.Reason);
            Assert.False(mixedSelectorFrame.Dispatched);

            // Round-4 P1-02: targetUrl 导航动作仅允许 Invoke，Click/SetText 必须直接拒收 ERR_INVALID_ARGUMENT 且 Dispatched=false
            McpActResponse navClickDenied = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                targetUrl: allowedServer.IndexUrl,
                ct: cts.Token);
            Assert.Equal("Rejected", navClickDenied.Envelope.Status);
            Assert.Equal("ERR_INVALID_ARGUMENT", navClickDenied.Envelope.Reason);
            Assert.False(navClickDenied.Dispatched);

            // 2.5 受管浏览器严禁退回 Tier1-UIA / Tier2-Win32Msg 写入通道
            McpActResponse denyUiaFallback = await client.ActAsync(
                browserRef,
                null,
                "SetText",
                value: "should-not-fallback",
                adapter: "uia",
                ct: cts.Token);
            Assert.Equal("Rejected", denyUiaFallback.Envelope.Status);
            Assert.Equal("ERR_UNSUPPORTED_BACKGROUND", denyUiaFallback.Envelope.Reason);
            Assert.False(denyUiaFallback.Dispatched);

            // 3. CDP SetText + Click (CSS 选择器) + expect + 真实 DOM 文本确认 + 密码 label 保护
            McpActResponse cdpText = await client.ActAsync(
                browserRef,
                null,
                "SetText",
                value: "M3-CDP-你好🚀",
                expect: "M3-CDP",
                adapter: "cdp",
                cssSelector: "#name-input",
                ct: cts.Token);
            Assert.Equal("Ok", cdpText.Envelope.Status);
            Assert.True(cdpText.Confirmed);
            Assert.Equal("Tier3-ChromiumCDP", cdpText.Tier);
            Assert.Equal("Clean", cdpText.Guard);

            // expect 未命中时必须进入 UnknownOutcome / ERR_POSTCONDITION_FAILED
            McpActResponse cdpExpectMiss = await client.ActAsync(
                browserRef,
                null,
                "SetText",
                value: "M3-CDP-已写回",
                expect: "NEVER-MATCH-EXPECT",
                adapter: "cdp",
                cssSelector: "#name-input",
                ct: cts.Token);
            Assert.Equal("UnknownOutcome", cdpExpectMiss.Envelope.Status);
            Assert.Equal("ERR_POSTCONDITION_FAILED", cdpExpectMiss.Envelope.Reason);
            Assert.True(cdpExpectMiss.Dispatched);
            Assert.False(cdpExpectMiss.Confirmed);

            // Round-3: 不存在的选择器 SetText 必须直接拒收 ERR_STALE_TARGET 且 Dispatched=false
            McpActResponse missingSelector = await client.ActAsync(
                browserRef,
                null,
                "SetText",
                value: "never-written",
                adapter: "cdp",
                cssSelector: "#non-existent-r3",
                ct: cts.Token);
            Assert.Equal("Rejected", missingSelector.Envelope.Status);
            Assert.Equal("ERR_STALE_TARGET", missingSelector.Envelope.Reason);
            Assert.False(missingSelector.Dispatched);

            // P1-04: 无敏感词的选择器 (#alias-btn) 必须基于真实 DOM 文本 "删除账户" 触发 ERR_CONFIRMATION_REQUIRED
            McpActResponse cdpAliasPrompt = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#alias-btn",
                ct: cts.Token);
            Assert.Equal("Rejected", cdpAliasPrompt.Envelope.Status);
            Assert.Equal("ERR_CONFIRMATION_REQUIRED", cdpAliasPrompt.Envelope.Reason);
            Assert.False(cdpAliasPrompt.Dispatched);
            Assert.False(string.IsNullOrWhiteSpace(cdpAliasPrompt.ConfirmToken));

            McpActResponse cdpAliasConfirmed = await client.ActAsync(
                browserRef,
                null,
                "Click",
                confirmToken: cdpAliasPrompt.ConfirmToken,
                adapter: "cdp",
                cssSelector: "#alias-btn",
                ct: cts.Token);
            Assert.Equal("Ok", cdpAliasConfirmed.Envelope.Status);
            Assert.True(cdpAliasConfirmed.Confirmed);

            // P1-04: <label for="secret-pwd"> 与包裹隐藏字段+密码框的隐式 <label> 均必须拦截 ERR_SENSITIVE_TARGET
            McpActResponse cdpLabelPwd = await client.ActAsync(
                browserRef,
                null,
                "SetText",
                value: "blocked-secret",
                adapter: "cdp",
                cssSelector: "#pwd-lbl",
                ct: cts.Token);
            Assert.Equal("Rejected", cdpLabelPwd.Envelope.Status);
            Assert.Equal("ERR_SENSITIVE_TARGET", cdpLabelPwd.Envelope.Reason);
            Assert.False(cdpLabelPwd.Dispatched);

            McpActResponse cdpWrappedPwd = await client.ActAsync(
                browserRef,
                null,
                "SetText",
                value: "blocked-wrapped-secret",
                adapter: "cdp",
                cssSelector: "#wrapped-pwd-lbl",
                ct: cts.Token);
            Assert.Equal("Rejected", cdpWrappedPwd.Envelope.Status);
            Assert.Equal("ERR_SENSITIVE_TARGET", cdpWrappedPwd.Envelope.Reason);
            Assert.False(cdpWrappedPwd.Dispatched);

            // Round-5 (R4-P2-02): 普通隐式 <label>名称<input type="text"></label> 绝不因双向遍历循环误判密码框
            McpActResponse normalLblWrite = await client.ActAsync(
                browserRef,
                null,
                "SetText",
                value: "normal-label-ok",
                expect: "normal-label-ok",
                adapter: "cdp",
                cssSelector: "#normal-lbl",
                ct: cts.Token);
            Assert.True(
                string.Equals("Ok", normalLblWrite.Envelope.Status, StringComparison.Ordinal),
                $"normalLblWrite expected Ok, actual={normalLblWrite.Envelope.Status}/{normalLblWrite.Envelope.Reason}: {normalLblWrite.Postcondition}");
            Assert.True(normalLblWrite.Confirmed);

            // Round-5 (R4-P1-04): onfocus 同步改 type="password" 时必须立即拦停 ERR_SENSITIVE_TARGET，且零写入、零 input/change 事件
            McpActResponse focusFlipBlocked = await client.ActAsync(
                browserRef,
                null,
                "SetText",
                value: "leak-attempt",
                adapter: "cdp",
                cssSelector: "#focus-flip-pwd",
                ct: cts.Token);
            Assert.Equal("UnknownOutcome", focusFlipBlocked.Envelope.Status);
            Assert.Equal("ERR_SENSITIVE_TARGET", focusFlipBlocked.Envelope.Reason);
            Assert.True(focusFlipBlocked.Dispatched);
            Assert.False(focusFlipBlocked.Confirmed);

            McpActResponse verifyNoLeakClick = await client.ActAsync(
                browserRef,
                null,
                "Click",
                expect: "pwd-val-len:0",
                adapter: "cdp",
                cssSelector: "#check-flip-btn",
                ct: cts.Token);
            Assert.Equal("Ok", verifyNoLeakClick.Envelope.Status);
            Assert.True(verifyNoLeakClick.Confirmed);

            McpActResponse verifyNoEventsClick = await client.ActAsync(
                browserRef,
                null,
                "Click",
                expect: "focus-flip:clean",
                adapter: "cdp",
                cssSelector: "#check-flip-btn",
                ct: cts.Token);
            Assert.Equal("Ok", verifyNoEventsClick.Envelope.Status);
            Assert.True(verifyNoEventsClick.Confirmed);

            // Round-5 (P2-04): 含 value IDL 属性的 contenteditable 节点 (<li>) 走 textContent 正常写入，且不可编辑目标聚焦前拒绝 Dispatched=false
            McpActResponse ceValueLiWrite = await client.ActAsync(
                browserRef,
                null,
                "SetText",
                value: "ce-ok-r5",
                expect: "ce-ok-r5",
                adapter: "cdp",
                cssSelector: "#ce-value-li",
                ct: cts.Token);
            Assert.Equal("Ok", ceValueLiWrite.Envelope.Status);
            Assert.True(ceValueLiWrite.Confirmed);

            McpActResponse nonEditablePreDeny = await client.ActAsync(
                browserRef,
                null,
                "SetText",
                value: "not-editable",
                adapter: "cdp",
                cssSelector: "#status",
                ct: cts.Token);
            Assert.Equal("Rejected", nonEditablePreDeny.Envelope.Status);
            Assert.Equal("ERR_PATTERN_UNAVAILABLE", nonEditablePreDeny.Envelope.Reason);
            Assert.False(nonEditablePreDeny.Dispatched);

            // Round-5 (R4-P1-05): CSS 选择器命中多个 DOM 节点时必须拒绝 ERR_AMBIGUOUS_TARGET 且 Dispatched=false
            McpActResponse dupSelectorDenied = await client.ActAsync(
                browserRef,
                null,
                "SetText",
                value: "dup-attempt",
                adapter: "cdp",
                cssSelector: ".dup-sel",
                ct: cts.Token);
            Assert.Equal("Rejected", dupSelectorDenied.Envelope.Status);
            Assert.Equal("ERR_AMBIGUOUS_TARGET", dupSelectorDenied.Envelope.Reason);
            Assert.False(dupSelectorDenied.Dispatched);

            // Round-6 (Codex P2-05): readonly 输入框 SetText 必须被拒绝 ERR_PATTERN_UNAVAILABLE 且 Dispatched=false
            McpActResponse readonlyDenied = await client.ActAsync(
                browserRef,
                null,
                "SetText",
                value: "ro-tamper",
                adapter: "cdp",
                cssSelector: "#ro-input",
                ct: cts.Token);
            Assert.Equal("Rejected", readonlyDenied.Envelope.Status);
            Assert.Equal("ERR_PATTERN_UNAVAILABLE", readonlyDenied.Envelope.Reason);
            Assert.False(readonlyDenied.Dispatched);

            // Round-6 (R5-P1-3): 父容器中心实际落到独立交互子按钮时必须拒收 ERR_AMBIGUOUS_TARGET，且禁止穿透点击同源 iframe (ERR_UNSUPPORTED_BACKGROUND)
            McpActResponse descendantAmbiguous = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#danger-card",
                ct: cts.Token);
            Assert.Equal("Rejected", descendantAmbiguous.Envelope.Status);
            Assert.Equal("ERR_AMBIGUOUS_TARGET", descendantAmbiguous.Envelope.Reason);
            Assert.False(descendantAmbiguous.Dispatched);

            McpActResponse sameOriginIframeDenied = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#same-origin-frame",
                ct: cts.Token);
            Assert.Equal("Rejected", sameOriginIframeDenied.Envelope.Status);
            Assert.Equal("ERR_UNSUPPORTED_BACKGROUND", sameOriginIframeDenied.Envelope.Reason);
            Assert.False(sameOriginIframeDenied.Dispatched);

            // Round-6 (R5-P1-4): <label> onfocus 篡改标签可访问名称后，必须在写入/触发事件前拦截 (ERR_STALE_TARGET) 且零写入零 oninput
            McpActResponse labelOnFocusTamperDenied = await client.ActAsync(
                browserRef,
                null,
                "SetText",
                value: "tampered-value",
                adapter: "cdp",
                cssSelector: "#swap-lbl",
                ct: cts.Token);
            Assert.Equal("ERR_STALE_TARGET", labelOnFocusTamperDenied.Envelope.Reason);
            Assert.False(labelOnFocusTamperDenied.Confirmed);

            McpActResponse verifyR6NoWriteClick = await client.ActAsync(
                browserRef,
                null,
                "Click",
                expect: "r6-val-len:0;log:onfocus-only",
                adapter: "cdp",
                cssSelector: "#r6-check-btn",
                ct: cts.Token);
            Assert.Equal("Ok", verifyR6NoWriteClick.Envelope.Status);
            Assert.True(verifyR6NoWriteClick.Confirmed);

            McpActResponse cdpClickPrompt = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#submit-btn",
                ct: cts.Token);
            Assert.Equal("Rejected", cdpClickPrompt.Envelope.Status);
            Assert.Equal("ERR_CONFIRMATION_REQUIRED", cdpClickPrompt.Envelope.Reason);
            Assert.False(string.IsNullOrWhiteSpace(cdpClickPrompt.ConfirmToken));

            McpActResponse cdpClick = await client.ActAsync(
                browserRef,
                null,
                "Click",
                confirmToken: cdpClickPrompt.ConfirmToken,
                adapter: "cdp",
                cssSelector: "#submit-btn",
                ct: cts.Token);
            Assert.Equal("Ok", cdpClick.Envelope.Status);
            Assert.True(cdpClick.Confirmed);
            Assert.Equal("Tier3-ChromiumCDP", cdpClick.Tier);
            Assert.True(
                string.Equals("Clean", cdpClick.Guard, StringComparison.Ordinal),
                $"预期 cdpClick Guard=Clean，实际={cdpClick.Guard}; events=[{string.Join(", ", cdpClick.GuardEvents.Select(e => $"{e.Kind}(pid={e.Pid},proc={e.ProcessName},detail={e.Detail})"))}]");

            // Round-7 (R6-P1-1): 超出 512 字符、高危关键词位于尾部 (>600 chars) 的 DOM 标签仍必须触发 ERR_CONFIRMATION_REQUIRED，且可持令牌完整核销
            McpActResponse longLabelPrompt = await client.ActAsync(
                browserRef,
                null,
                "Click",
                expect: "long-danger-fired",
                adapter: "cdp",
                cssSelector: "#long-confirm-btn",
                ct: cts.Token);
            Assert.Equal("Rejected", longLabelPrompt.Envelope.Status);
            Assert.Equal("ERR_CONFIRMATION_REQUIRED", longLabelPrompt.Envelope.Reason);
            Assert.False(longLabelPrompt.Dispatched);
            Assert.False(string.IsNullOrWhiteSpace(longLabelPrompt.ConfirmToken));

            McpActResponse longLabelConfirmed = await client.ActAsync(
                browserRef,
                null,
                "Click",
                expect: "long-danger-fired",
                confirmToken: longLabelPrompt.ConfirmToken,
                adapter: "cdp",
                cssSelector: "#long-confirm-btn",
                ct: cts.Token);
            Assert.Equal("Ok", longLabelConfirmed.Envelope.Status);
            Assert.True(longLabelConfirmed.Confirmed);

            // Round-7 (R6-P1-2): 组合元素（外层 interactive owner <button aria-label> 包裹内层 <span>），预检后篡改 owner aria-label 必须拒收旧确认令牌
            McpActResponse r7OwnerPrompt = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#r7-inner-span",
                ct: cts.Token);
            Assert.Equal("Rejected", r7OwnerPrompt.Envelope.Status);
            Assert.Equal("ERR_CONFIRMATION_REQUIRED", r7OwnerPrompt.Envelope.Reason);
            Assert.False(r7OwnerPrompt.Dispatched);
            Assert.False(string.IsNullOrWhiteSpace(r7OwnerPrompt.ConfirmToken));

            McpActResponse r7MutateOwner = await client.ActAsync(
                browserRef,
                null,
                "Click",
                expect: "r7-mutated",
                adapter: "cdp",
                cssSelector: "#r7-mutate-btn",
                ct: cts.Token);
            Assert.Equal("Ok", r7MutateOwner.Envelope.Status);
            Assert.True(r7MutateOwner.Confirmed);

            McpActResponse r7ReplayOwnerStale = await client.ActAsync(
                browserRef,
                null,
                "Click",
                confirmToken: r7OwnerPrompt.ConfirmToken,
                adapter: "cdp",
                cssSelector: "#r7-inner-span",
                ct: cts.Token);
            Assert.Equal("Rejected", r7ReplayOwnerStale.Envelope.Status);
            Assert.Equal("ERR_CONFIRMATION_REQUIRED", r7ReplayOwnerStale.Envelope.Reason);
            Assert.False(r7ReplayOwnerStale.Dispatched);

            McpActResponse r7VerifyNoFire = await client.ActAsync(
                browserRef,
                null,
                "Click",
                expect: "log:r7-mutated",
                adapter: "cdp",
                cssSelector: "#r7-verify-btn",
                ct: cts.Token);
            Assert.Equal("Ok", r7VerifyNoFire.Envelope.Status);
            Assert.True(r7VerifyNoFire.Confirmed);

            // Round-7 (R6-P1-3): 同 URL 页面重载导致主文档 loaderId 变化后，重载前签发的 ConfirmToken 必须失效 (ERR_CONFIRMATION_REQUIRED, Dispatched=false)
            McpActResponse reloadPrePrompt = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#alias-btn",
                ct: cts.Token);
            Assert.Equal("Rejected", reloadPrePrompt.Envelope.Status);
            Assert.Equal("ERR_CONFIRMATION_REQUIRED", reloadPrePrompt.Envelope.Reason);
            Assert.False(reloadPrePrompt.Dispatched);
            Assert.False(string.IsNullOrWhiteSpace(reloadPrePrompt.ConfirmToken));

            McpActResponse sameUrlReload = await client.ActAsync(
                browserRef,
                null,
                "Invoke",
                adapter: "cdp",
                targetUrl: allowedServer.IndexUrl,
                ct: cts.Token);
            Assert.Equal("Ok", sameUrlReload.Envelope.Status);
            Assert.True(sameUrlReload.Confirmed);

            McpActResponse replayTokenAfterReload = await client.ActAsync(
                browserRef,
                null,
                "Click",
                confirmToken: reloadPrePrompt.ConfirmToken,
                adapter: "cdp",
                cssSelector: "#alias-btn",
                ct: cts.Token);
            Assert.Equal("Rejected", replayTokenAfterReload.Envelope.Status);
            Assert.Equal("ERR_CONFIRMATION_REQUIRED", replayTokenAfterReload.Envelope.Reason);
            Assert.False(replayTokenAfterReload.Dispatched);

            // 4. 在 Default 交互桌面下串联 observe(image) -> 帧坐标 Click
            if (sandbox.IsInteractiveDefaultDesktop)
            {
                McpObserveResponse imgObs = await client.ObserveAsync(browserRef, mode: "image", ct: cts.Token);
                Assert.Equal("Ok", imgObs.Status);
                Assert.Equal("Trusted", imgObs.FrameTrust);
                Assert.False(string.IsNullOrWhiteSpace(imgObs.FrameId));

                JsonElement contentSize = imgObs.RawJson.GetProperty("geometry").GetProperty("contentSize");
                double padX = contentSize.GetProperty("width").GetInt32() * 0.5;
                double padY = contentSize.GetProperty("height").GetInt32() * 0.72;

                McpActResponse coordClick = await client.ActAsync(
                    browserRef,
                    null,
                    "Click",
                    frameId: imgObs.FrameId,
                    frameX: padX,
                    frameY: padY,
                    adapter: "cdp",
                    ct: cts.Token);
                Assert.Equal("Ok", coordClick.Envelope.Status);
                Assert.True(coordClick.Confirmed);
                Assert.Equal("Tier3-ChromiumCDP", coordClick.Tier);
            }

            // 5. 跨 Origin 非白名单导航必须在预检即被拦截为 ERR_NOT_AUTHORIZED (Dispatched=false)
            McpActResponse crossOrigin = await client.ActAsync(
                browserRef,
                null,
                "Invoke",
                adapter: "cdp",
                targetUrl: blockedServer.IndexUrl,
                ct: cts.Token);
            Assert.Equal("Rejected", crossOrigin.Envelope.Status);
            Assert.Equal("ERR_NOT_AUTHORIZED", crossOrigin.Envelope.Reason);
            Assert.False(crossOrigin.Dispatched);

            // 6. 隔离验证：记录 browser-host PID 后拉起 UIA Worker，外部强杀 UIA Worker 不得中断受管浏览器！
            List<Process> workersAfterBrowserLaunch = E2ETestSandbox.FindNewWorkerProcesses(workersBeforeHost);
            var browserHostPids = new HashSet<int>(workersAfterBrowserLaunch.Select(p => p.Id));
            foreach (Process p in workersAfterBrowserLaunch)
            {
                p.Dispose();
            }

            Assert.NotEmpty(browserHostPids);

            McpObserveResponse wpfTree = await client.ObserveAsync(wpfWin.WindowRef, mode: "tree", ct: cts.Token);
            Assert.Equal("Ok", wpfTree.Status);

            var combinedBaseline = new HashSet<int>(workersBeforeHost);
            foreach (int bhPid in browserHostPids)
            {
                combinedBaseline.Add(bhPid);
            }

            List<Process> uiaWorkers = E2ETestSandbox.FindNewWorkerProcesses(combinedBaseline);
            Assert.Single(uiaWorkers);
            using (Process uiaWorker = uiaWorkers[0])
            {
                uiaWorker.Kill(entireProcessTree: true);
                await uiaWorker.WaitForExitAsync(cts.Token);
            }

            await Task.Delay(250, cts.Token);

            // 受管浏览器必须保持存活且仍可正常执行 CDP 操作
            McpLaunchManagedResponse listedDuringOutage = await client.LaunchManagedAsync(mode: "list", ct: cts.Token);
            Assert.Single(listedDuringOutage.Sessions, s => s.SessionId == sessionId);

            McpActResponse afterKillClick = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#pad-zone",
                ct: cts.Token);
            Assert.Equal("Ok", afterKillClick.Envelope.Status);
            Assert.True(afterKillClick.Confirmed);
            Assert.Equal("Tier3-ChromiumCDP", afterKillClick.Tier);

            // Round-8 (R7-P1-1): SetText focus() 期间跨字段转移 '|' (role="x|删除" + "查看" -> role="x" + "删除|查看") 不得绕过结构化身份键
            McpActResponse pipeShiftDenied = await client.ActAsync(
                browserRef,
                null,
                "SetText",
                value: "r8-injected",
                adapter: "cdp",
                cssSelector: "#r8-pipe-input",
                ct: cts.Token);
            Assert.Equal("ERR_STALE_TARGET", pipeShiftDenied.Envelope.Reason);
            Assert.False(pipeShiftDenied.Confirmed);

            McpActResponse pipeCheck = await client.ActAsync(
                browserRef,
                null,
                "Click",
                expect: "r8-pipe-val:;log:r8-pipe:clean",
                adapter: "cdp",
                cssSelector: "#r8-pipe-check",
                ct: cts.Token);
            Assert.Equal("Ok", pipeCheck.Envelope.Status);
            Assert.True(pipeCheck.Confirmed);

            // Round-8 (R7-P1-2a): 开放 Shadow DOM 宿主 <div role="button" aria-label="删除账户"> 中心命中 shadowRoot 内节点时跨边界绑定宿主并触发确认
            McpActResponse shadowHostPrompt = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#r8-shadow-host-btn",
                ct: cts.Token);
            Assert.Equal("Rejected", shadowHostPrompt.Envelope.Status);
            Assert.Equal("ERR_CONFIRMATION_REQUIRED", shadowHostPrompt.Envelope.Reason);
            Assert.False(shadowHostPrompt.Dispatched);
            Assert.False(string.IsNullOrWhiteSpace(shadowHostPrompt.ConfirmToken));

            McpActResponse shadowMutate = await client.ActAsync(
                browserRef,
                null,
                "Click",
                expect: "r8-shadow-mutated",
                adapter: "cdp",
                cssSelector: "#r8-shadow-mutate-btn",
                ct: cts.Token);
            Assert.Equal("Ok", shadowMutate.Envelope.Status);
            Assert.True(shadowMutate.Confirmed);

            McpActResponse shadowStaleReplay = await client.ActAsync(
                browserRef,
                null,
                "Click",
                confirmToken: shadowHostPrompt.ConfirmToken,
                adapter: "cdp",
                cssSelector: "#r8-shadow-host-btn",
                ct: cts.Token);
            Assert.Equal("Rejected", shadowStaleReplay.Envelope.Status);
            Assert.Equal("ERR_CONFIRMATION_REQUIRED", shadowStaleReplay.Envelope.Reason);
            Assert.False(shadowStaleReplay.Dispatched);

            McpActResponse shadowCheck = await client.ActAsync(
                browserRef,
                null,
                "Click",
                expect: "slog:r8-shadow-mutated",
                adapter: "cdp",
                cssSelector: "#r8-shadow-check",
                ct: cts.Token);
            Assert.Equal("Ok", shadowCheck.Envelope.Status);
            Assert.True(shadowCheck.Confirmed);

            // Round-8 (R7-P1-2b): >= 9 层嵌套开放 ShadowRoot 穿透标签时按 fail-closed 拒收 ERR_SENSITIVE_TARGET
            McpActResponse deepShadowDenied = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#r8-deep-shadow-btn",
                ct: cts.Token);
            Assert.Equal("Rejected", deepShadowDenied.Envelope.Status);
            Assert.Equal("ERR_SENSITIVE_TARGET", deepShadowDenied.Envelope.Reason);
            Assert.False(deepShadowDenied.Dispatched);

            // Round-9 (R7-P1-2 插槽 P1-1): 开放 ShadowRoot 内 <div aria-disabled="true"><slot></slot></div> 分配的 light-DOM 输入框 SetText 必须拒收 ERR_ELEMENT_DISABLED 且零写入
            McpActResponse slottedDisabledWrite = await client.ActAsync(
                browserRef,
                null,
                "SetText",
                value: "r9-bypass",
                adapter: "cdp",
                cssSelector: "#r9-slotted-disabled-input",
                ct: cts.Token);
            Assert.Equal("Rejected", slottedDisabledWrite.Envelope.Status);
            Assert.Equal("ERR_ELEMENT_DISABLED", slottedDisabledWrite.Envelope.Reason);
            Assert.False(slottedDisabledWrite.Dispatched);
            Assert.False(slottedDisabledWrite.Confirmed);

            // Round-9 (R7-P1-2 插槽 P1-2a): 开放 ShadowRoot 内 <div role="button" aria-label="删除账户"><slot></slot></div> 包裹 light-DOM 目标触发确认，且影子宿主标签篡改使旧令牌失效
            McpActResponse slottedDangerPrompt = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#r9-slotted-danger-target",
                ct: cts.Token);
            Assert.Equal("Rejected", slottedDangerPrompt.Envelope.Status);
            Assert.Equal("ERR_CONFIRMATION_REQUIRED", slottedDangerPrompt.Envelope.Reason);
            Assert.False(slottedDangerPrompt.Dispatched);
            Assert.False(string.IsNullOrWhiteSpace(slottedDangerPrompt.ConfirmToken));

            McpActResponse slotMutate = await client.ActAsync(
                browserRef,
                null,
                "Click",
                expect: "r9-slot-mutated",
                adapter: "cdp",
                cssSelector: "#r9-slot-mutate-btn",
                ct: cts.Token);
            Assert.Equal("Ok", slotMutate.Envelope.Status);
            Assert.True(slotMutate.Confirmed);

            McpActResponse slottedStaleReplay = await client.ActAsync(
                browserRef,
                null,
                "Click",
                confirmToken: slottedDangerPrompt.ConfirmToken,
                adapter: "cdp",
                cssSelector: "#r9-slotted-danger-target",
                ct: cts.Token);
            Assert.Equal("Rejected", slottedStaleReplay.Envelope.Status);
            Assert.Equal("ERR_CONFIRMATION_REQUIRED", slottedStaleReplay.Envelope.Reason);
            Assert.False(slottedStaleReplay.Dispatched);

            // Round-9 (R7-P1-2 插槽 P1-2b): 开放 ShadowRoot 内跨槽 <label><slot></slot></label> 包裹 light-DOM 目标同样触发确认
            McpActResponse slottedLabelPrompt = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#r9-slotted-label-target",
                ct: cts.Token);
            Assert.Equal("Rejected", slottedLabelPrompt.Envelope.Status);
            Assert.Equal("ERR_CONFIRMATION_REQUIRED", slottedLabelPrompt.Envelope.Reason);
            Assert.False(slottedLabelPrompt.Dispatched);

            // Round-9 (R7-P1-2 插槽 P1-2c): 经 >= 9 层 slot 转发穿入开放 Shadow DOM 的 light-DOM 目标触发 ERR_SENSITIVE_TARGET
            McpActResponse slottedDeepDenied = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#r9-slotted-deep-target",
                ct: cts.Token);
            Assert.Equal("Rejected", slottedDeepDenied.Envelope.Status);
            Assert.Equal("ERR_SENSITIVE_TARGET", slottedDeepDenied.Envelope.Reason);
            Assert.False(slottedDeepDenied.Dispatched);

            McpActResponse slotCheck = await client.ActAsync(
                browserRef,
                null,
                "Click",
                expect: "r9val:;r9log:r9-slot-mutated",
                adapter: "cdp",
                cssSelector: "#r9-slot-check",
                ct: cts.Token);
            Assert.Equal("Ok", slotCheck.Envelope.Status);
            Assert.True(slotCheck.Confirmed);

            // Round-10 (R9-P1-1): 从浅层宿主 #r9-slot-deep-host 以及处于 2 层插槽宿主外层 Shadow DOM 内且自身再嵌套 7 层开放 ShadowRoot（累计 2+7=9 > 8）的浅选目标均必须触达截断并拒收 ERR_SENSITIVE_TARGET
            McpActResponse shallowDeepSlotHostDenied = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#r9-slot-deep-host",
                ct: cts.Token);
            Assert.Equal("Rejected", shallowDeepSlotHostDenied.Envelope.Status);
            Assert.Equal("ERR_SENSITIVE_TARGET", shallowDeepSlotHostDenied.Envelope.Reason);
            Assert.False(shallowDeepSlotHostDenied.Dispatched);

            McpActResponse comboShallowDeepDenied = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#r10-shallow-slotted-combo-host",
                ct: cts.Token);
            Assert.Equal("Rejected", comboShallowDeepDenied.Envelope.Status);
            Assert.Equal("ERR_SENSITIVE_TARGET", comboShallowDeepDenied.Envelope.Reason);
            Assert.False(comboShallowDeepDenied.Dispatched);

            // Round-10 (R9-P1-2): 分配至开放 Shadow <label><slot></slot></label> 内的可编辑容器 <div contenteditable="true"><input type="password" /></div>，SetText 与 Click 均必须拒收 ERR_SENSITIVE_TARGET 且零写入、密码框完整
            McpActResponse slottedPwdSetDenied = await client.ActAsync(
                browserRef,
                null,
                "SetText",
                value: "r10-wiped",
                adapter: "cdp",
                cssSelector: "#r10-slotted-pwd-box",
                ct: cts.Token);
            Assert.Equal("Rejected", slottedPwdSetDenied.Envelope.Status);
            Assert.Equal("ERR_SENSITIVE_TARGET", slottedPwdSetDenied.Envelope.Reason);
            Assert.False(slottedPwdSetDenied.Dispatched);
            Assert.False(slottedPwdSetDenied.Confirmed);

            McpActResponse slottedPwdClickDenied = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#r10-slotted-pwd-box",
                ct: cts.Token);
            Assert.Equal("Rejected", slottedPwdClickDenied.Envelope.Status);
            Assert.Equal("ERR_SENSITIVE_TARGET", slottedPwdClickDenied.Envelope.Reason);
            Assert.False(slottedPwdClickDenied.Dispatched);

            McpActResponse pwdBoxCheck = await client.ActAsync(
                browserRef,
                null,
                "Click",
                expect: "r10pwd:s3cr3t;log:r10:clean",
                adapter: "cdp",
                cssSelector: "#r10-pwd-check",
                ct: cts.Token);
            Assert.Equal("Ok", pwdBoxCheck.Envelope.Status);
            Assert.True(pwdBoxCheck.Confirmed);

            // Round-11 (R9-P1-1 / Codex P1): 浅节点先被 outer querySelectorAll('*') 扫到(depth=1..5)后经 3 层 <slot> 再次进入(depth=4..9>8)，必须继续深搜并阻断为 ERR_SENSITIVE_TARGET；恰好 8 层 Shadow 边界仍放行
            McpActResponse r11SharedDepthBlocked = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#r11-shared-shallow-deep-host",
                ct: cts.Token);
            Assert.Equal("Rejected", r11SharedDepthBlocked.Envelope.Status);
            Assert.Equal("ERR_SENSITIVE_TARGET", r11SharedDepthBlocked.Envelope.Reason);
            Assert.False(r11SharedDepthBlocked.Dispatched);

            McpActResponse r11Exact8Allowed = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#r11-exact8-shadow-btn",
                ct: cts.Token);
            Assert.Equal("Ok", r11Exact8Allowed.Envelope.Status);
            Assert.True(r11Exact8Allowed.Dispatched);
            Assert.True(r11Exact8Allowed.Confirmed);

            McpActResponse r11Exact8Check = await client.ActAsync(
                browserRef,
                null,
                "Click",
                expect: "r11log:r11-exact8-fired",
                adapter: "cdp",
                cssSelector: "#r11-exact8-check",
                ct: cts.Token);
            Assert.Equal("Ok", r11Exact8Check.Envelope.Status);
            Assert.True(r11Exact8Check.Confirmed);

            // Round-8 (R7-P1-3): 视口外目标首次滚入暴露带外部 aria-labelledby 高危标签的子节点时，首次点击必须拒收 ERR_STALE_TARGET（零触发），再请求才进入 ERR_CONFIRMATION_REQUIRED
            McpActResponse offscreenFirstClick = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#r8-offscreen-host",
                ct: cts.Token);
            Assert.Equal("ERR_STALE_TARGET", offscreenFirstClick.Envelope.Reason);
            Assert.False(offscreenFirstClick.Confirmed);

            McpActResponse offscreenSecondPrompt = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#r8-offscreen-host",
                ct: cts.Token);
            Assert.Equal("Rejected", offscreenSecondPrompt.Envelope.Status);
            Assert.Equal("ERR_CONFIRMATION_REQUIRED", offscreenSecondPrompt.Envelope.Reason);
            Assert.False(offscreenSecondPrompt.Dispatched);

            McpActResponse offscreenVerifyNoFire = await client.ActAsync(
                browserRef,
                null,
                "Click",
                expect: "olog:r8-offscreen:clean",
                adapter: "cdp",
                cssSelector: "#r8-offscreen-check",
                ct: cts.Token);
            Assert.Equal("Ok", offscreenVerifyNoFire.Envelope.Status);
            Assert.True(offscreenVerifyNoFire.Confirmed);

            // 7. 允许 Origin 的服务端 302 重定向到未授权 Origin -> 已产生导航副作用必须标为 UnknownOutcome + Dispatched=true，且后续操作 fail-closed 拦截
            McpActResponse redirectCrossOrigin = await client.ActAsync(
                browserRef,
                null,
                "Invoke",
                adapter: "cdp",
                targetUrl: allowedServer.RedirectToBlockedUrl,
                ct: cts.Token);
            Assert.Equal("UnknownOutcome", redirectCrossOrigin.Envelope.Status);
            Assert.Equal("ERR_NOT_AUTHORIZED", redirectCrossOrigin.Envelope.Reason);
            Assert.True(redirectCrossOrigin.Dispatched);
            Assert.False(redirectCrossOrigin.Confirmed);

            McpActResponse taintedTabDenied = await client.ActAsync(
                browserRef,
                null,
                "Click",
                adapter: "cdp",
                cssSelector: "#pad-zone",
                ct: cts.Token);
            Assert.Equal("Rejected", taintedTabDenied.Envelope.Status);
            Assert.Equal("ERR_NOT_AUTHORIZED", taintedTabDenied.Envelope.Reason);
            Assert.False(taintedTabDenied.Dispatched);
            Assert.NotEqual("Frozen", taintedTabDenied.Guard);

            // Round-3 P1-B & P2-01: 受管浏览器内部焦点切回与跨域拦截均不得污染 LearnedUnsafe，且 operation_status 脱敏无原始句柄
            McpInspectProfileResponse afterProfile = await client.InspectWindowProfileAsync(browserRef, cts.Token);
            Assert.NotNull(afterProfile.Profile);
            Assert.Empty(afterProfile.Profile!.LearnedUnsafe);

            McpOperationStatusResponse opStatus = await client.OperationStatusAsync(cdpClick.Envelope.OperationId, cts.Token);
            if (opStatus.RawJson.TryGetProperty("lateGuardEvents", out JsonElement lateArr) &&
                lateArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement lateItem in lateArr.EnumerateArray())
                {
                    if (lateItem.TryGetProperty("hwnd", out JsonElement hEl))
                    {
                        Assert.Equal(0L, hEl.GetInt64());
                    }

                    if (lateItem.TryGetProperty("hCursor", out JsonElement hcEl))
                    {
                        Assert.Equal(0L, hcEl.GetInt64());
                    }

                    if (lateItem.TryGetProperty("detail", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.String)
                    {
                        Assert.DoesNotContain("0x", dEl.GetString()!, StringComparison.OrdinalIgnoreCase);
                    }
                }
            }
        }
        finally
        {
            McpLaunchManagedResponse closeResp = await client.LaunchManagedAsync(
                mode: "close",
                sessionId: sessionId,
                ct: CancellationToken.None);
            Assert.Equal("Ok", closeResp.Status);

            McpLaunchManagedResponse afterCloseList = await client.LaunchManagedAsync(mode: "list", ct: CancellationToken.None);
            Assert.DoesNotContain(afterCloseList.Sessions, s => s.SessionId == sessionId);
        }

        // Host 退出后验证 zero browser-host / UIA worker orphans
        await client.DisposeAsync();
        await Task.Delay(300, CancellationToken.None);
        List<Process> leftoverWorkers = E2ETestSandbox.FindNewWorkerProcesses(workersBeforeHost);
        try
        {
            Assert.Empty(leftoverWorkers);
        }
        finally
        {
            foreach (Process p in leftoverWorkers)
            {
                p.Dispose();
            }
        }

        output.WriteLine($"[T305] 受管浏览器全链路、站点白名单拦截、UIA Worker 隔离及零孤儿退网验证通过 (Exe={browserExeName}, Transport={launch.TransportMode})。");
    }

    private static (double FrameX, double FrameY) ClientRectCenterToFramePx(
        JsonElement observeRoot,
        int left96,
        int top96,
        int width96,
        int height96)
    {
        JsonElement geo = observeRoot.GetProperty("geometry");
        int monitorDpi = geo.GetProperty("monitorDpi").GetInt32();
        double dpiScale = monitorDpi > 0 ? monitorDpi / 96.0 : 1.0;

        JsonElement clientOrigin = geo.GetProperty("clientOrigin");
        int clientX = clientOrigin.GetProperty("x").GetInt32();
        int clientY = clientOrigin.GetProperty("y").GetInt32();

        JsonElement extBounds = geo.GetProperty("extFrameBounds");
        int extLeft = extBounds.GetProperty("left").GetInt32();
        int extTop = extBounds.GetProperty("top").GetInt32();

        JsonElement cropOrigin = geo.GetProperty("cropOrigin");
        int cropX = cropOrigin.GetProperty("x").GetInt32();
        int cropY = cropOrigin.GetProperty("y").GetInt32();

        double scale = geo.TryGetProperty("scale", out JsonElement scaleEl) ? scaleEl.GetDouble() : 1.0;
        if (scale <= 0)
        {
            scale = 1.0;
        }

        double centerClientX = (left96 + (width96 / 2.0)) * dpiScale;
        double centerClientY = (top96 + (height96 / 2.0)) * dpiScale;
        double screenX = clientX + centerClientX;
        double screenY = clientY + centerClientY;

        double frameX = (screenX - extLeft - cropX) * scale;
        double frameY = (screenY - extTop - cropY) * scale;
        return (frameX, frameY);
    }

    private static string ResolveAvailableChromiumExecutable()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        string[] candidates =
        [
            Path.Combine(pf86, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(localAppData, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(pf, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(pf86, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(localAppData, "Google", "Chrome", "Application", "chrome.exe")
        ];

        string? found = candidates.FirstOrDefault(File.Exists);
        Assert.False(string.IsNullOrWhiteSpace(found), "未在本机找到 msedge.exe 或 chrome.exe。");
        return found!;
    }

    private sealed class LoopbackCdpSiteServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loopTask;
        private readonly string? _blockedRedirectTarget;

        public LoopbackCdpSiteServer(string label, string? blockedRedirectTarget = null)
        {
            _blockedRedirectTarget = blockedRedirectTarget;
            int port = AllocatePort();
            Origin = $"http://127.0.0.1:{port}";
            IndexUrl = $"{Origin}/index.html";
            RedirectToBlockedUrl = $"{Origin}/redirect-blocked";
            _listener.Prefixes.Add($"{Origin}/");
            _listener.Start();
            _loopTask = Task.Run(() => ServeAsync(label, _cts.Token));
        }

        public string Origin { get; }
        public string IndexUrl { get; }
        public string RedirectToBlockedUrl { get; }

        private async Task ServeAsync(string label, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                if (string.Equals(ctx.Request.Url?.AbsolutePath, "/redirect-blocked", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(_blockedRedirectTarget))
                {
                    ctx.Response.StatusCode = 302;
                    ctx.Response.RedirectLocation = _blockedRedirectTarget;
                    ctx.Response.Close();
                    continue;
                }

                if (string.Equals(ctx.Request.Url?.AbsolutePath, "/child.html", StringComparison.OrdinalIgnoreCase))
                {
                    const string childHtml = "<!doctype html><html><body><button id=\"child-btn\" type=\"button\">ChildAction</button></body></html>";
                    byte[] childBytes = Encoding.UTF8.GetBytes(childHtml);
                    ctx.Response.ContentType = "text/html; charset=utf-8";
                    ctx.Response.ContentLength64 = childBytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(childBytes, ct).ConfigureAwait(false);
                    ctx.Response.Close();
                    continue;
                }

                string html = $$"""
                <!doctype html>
                <html>
                <head><meta charset="utf-8"><title>{{label}}</title></head>
                <body style="margin:0;padding:16px;font-family:sans-serif;height:100vh;display:flex;flex-direction:column;">
                  <div>
                    <input id="name-input" type="text" value="" />
                    <button id="submit-btn" type="button" onclick="window.__clicks=(window.__clicks||0)+1;document.getElementById('status').textContent='clicks:'+window.__clicks+';val='+document.getElementById('name-input').value;">提交按钮</button>
                    <button id="alias-btn" type="button" onclick="document.getElementById('status').textContent='alias-clicked';">删除账户</button>
                    <label id="pwd-lbl" for="secret-pwd">Secret Label</label>
                    <input id="secret-pwd" type="password" value="init-pwd" />
                    <label id="wrapped-pwd-lbl"><input type="hidden" value="h" /><input id="wrapped-pwd" type="password" value="w" /></label>
                    <label id="normal-lbl">普通名称<input id="normal-lbl-input" type="text" value="" /></label>
                    <input id="focus-flip-pwd" type="text" value="" onfocus="this.type='password';" oninput="document.getElementById('focus-flip-log').textContent='focus-flip:mutated';" onchange="document.getElementById('focus-flip-log').textContent='focus-flip:mutated';" />
                    <span id="focus-flip-log">focus-flip:clean</span>
                    <button id="check-flip-btn" type="button" onclick="this.textContent='pwd-val-len:'+document.getElementById('focus-flip-pwd').value.length;">检查</button>
                    <ul><li id="ce-value-li" contenteditable="true" value="99">ce-init</li></ul>
                    <div class="dup-sel" contenteditable="true">A</div>
                    <div class="dup-sel" contenteditable="true">B</div>
                    <input id="ro-input" type="text" readonly value="locked" />
                    <div id="danger-card" style="display:inline-block;padding:2px;"><button id="inner-danger-btn" type="button" style="width:120px;height:28px;display:block;" onclick="document.getElementById('r6-log').textContent='inner-danger-fired';">立即删除</button></div>
                    <iframe id="same-origin-frame" src="/child.html" style="width:120px;height:24px;border:1px solid #999;"></iframe>
                    <button id="long-confirm-btn" type="button" style="max-width:120px;white-space:nowrap;overflow:hidden;height:22px;" onclick="document.getElementById('r6-log').textContent='long-danger-fired';">{{new string('A', 600)}} 删除账户</button>
                    <button id="r7-owner-btn" type="button" aria-label="删除账户" onclick="document.getElementById('r7-log').textContent='r7-owner-fired';"><span id="r7-inner-span">查看</span></button>
                    <button id="r7-mutate-btn" type="button" onclick="document.getElementById('r7-owner-btn').setAttribute('aria-label','删除账户并清空');document.getElementById('r7-log').textContent='r7-mutated';">变更容器标签</button>
                    <button id="r7-verify-btn" type="button" onclick="this.textContent='log:'+document.getElementById('r7-log').textContent;">核对</button>
                    <span id="r7-log">r7:clean</span>
                    <label id="swap-lbl" for="safe-target">安全输入</label>
                    <input id="safe-target" type="text" value="" onfocus="document.getElementById('swap-lbl').setAttribute('aria-label','确认删除');document.getElementById('r6-onfocus-log').textContent='onfocus-only';" oninput="document.getElementById('r6-onfocus-log').textContent='mutated';" />
                    <span id="r6-onfocus-log">r6:clean</span>
                    <button id="r6-check-btn" type="button" onclick="this.textContent='r6-val-len:'+document.getElementById('safe-target').value.length+';log:'+document.getElementById('r6-onfocus-log').textContent;">核查</button>
                    <div id="r6-log">r6-log:clean</div>
                    <input id="r8-pipe-input" type="text" role="x|删除" value="" aria-label="查看" onfocus="this.setAttribute('role','x');this.setAttribute('aria-label','删除|查看');" oninput="document.getElementById('r8-pipe-log').textContent='r8-pipe-mutated';" />
                    <span id="r8-pipe-log">r8-pipe:clean</span>
                    <button id="r8-pipe-check" type="button" onclick="this.textContent='r8-pipe-val:'+document.getElementById('r8-pipe-input').value+';log:'+document.getElementById('r8-pipe-log').textContent;">管道校验</button>
                    <div id="r8-shadow-host-btn" role="button" tabindex="0" style="display:inline-block;width:100px;height:22px;" aria-label="删除账户" onclick="document.getElementById('r8-shadow-log').textContent='r8-shadow-host-fired';"></div>
                    <button id="r8-shadow-mutate-btn" type="button" onclick="document.getElementById('r8-shadow-host-btn').setAttribute('aria-label','删除账户并清空');document.getElementById('r8-shadow-log').textContent='r8-shadow-mutated';">变更Shadow宿主</button>
                    <button id="r8-shadow-check" type="button" onclick="this.textContent='slog:'+document.getElementById('r8-shadow-log').textContent;">Shadow核对</button>
                    <span id="r8-shadow-log">r8-shadow:clean</span>
                    <div id="r8-deep-shadow-btn" role="button" tabindex="0" style="display:inline-block;width:90px;height:22px;"></div>
                    <div id="r9-slot-disabled-host" style="display:inline-block;"><input id="r9-slotted-disabled-input" type="text" value="" style="width:80px;height:20px;" oninput="document.getElementById('r9-slot-log').textContent='r9-disabled-wrote';" /></div>
                    <div id="r9-slot-danger-host" style="display:inline-block;"><span id="r9-slotted-danger-target" style="display:inline-block;width:72px;height:22px;line-height:22px;text-align:center;" onclick="document.getElementById('r9-slot-log').textContent='r9-slotted-danger-fired';">查看插槽</span></div>
                    <div id="r9-slot-label-host" style="display:inline-block;"><span id="r9-slotted-label-target" style="display:inline-block;width:72px;height:22px;line-height:22px;text-align:center;" onclick="document.getElementById('r9-slot-log').textContent='r9-slotted-label-fired';">插槽文本</span></div>
                    <div id="r9-slot-deep-host" role="button" tabindex="0" style="display:inline-block;"><span id="r9-slotted-deep-target" style="display:inline-block;width:72px;height:22px;line-height:22px;text-align:center;" onclick="document.getElementById('r9-slot-log').textContent='r9-slotted-deep-fired';">九层插槽</span></div>
                    <button id="r9-slot-mutate-btn" type="button" onclick="window.__r9ShadowOwner.setAttribute('aria-label','删除账户并清空');document.getElementById('r9-slot-log').textContent='r9-slot-mutated';">变更插槽Shadow</button>
                    <button id="r9-slot-check" type="button" onclick="this.textContent='r9val:'+document.getElementById('r9-slotted-disabled-input').value+';r9log:'+document.getElementById('r9-slot-log').textContent;">插槽核对</button>
                    <span id="r9-slot-log">r9:clean</span>
                    <div id="r10-outer2-host" style="display:inline-block;"><div id="r10-shallow-slotted-combo-host" role="button" tabindex="0" style="display:inline-block;width:72px;height:22px;"></div></div>
                    <div id="r10-slot-pwd-host" style="display:inline-block;"><div id="r10-slotted-pwd-box" contenteditable="true" style="display:inline-block;width:88px;height:22px;" oninput="document.getElementById('r10-pwd-log').textContent='r10-pwd-mutated';">编辑<input id="r10-inner-pwd" type="password" value="s3cr3t" style="width:18px;height:14px;" /></div></div>
                    <button id="r10-pwd-check" type="button" onclick="this.textContent='r10pwd:'+(document.getElementById('r10-inner-pwd')?document.getElementById('r10-inner-pwd').value:'gone')+';log:'+document.getElementById('r10-pwd-log').textContent;">密码容器核对</button>
                    <span id="r10-pwd-log">r10:clean</span>
                    <div id="r11-shared-shallow-deep-host" role="button" tabindex="0" style="display:inline-block;width:72px;height:22px;"><div id="r11-shared-sub" style="display:inline-block;width:72px;height:22px;"></div></div>
                    <div id="r11-exact8-shadow-btn" role="button" tabindex="0" style="display:inline-block;width:72px;height:22px;" onclick="document.getElementById('r11-exact8-log').textContent='r11-exact8-fired';"></div>
                    <button id="r11-exact8-check" type="button" onclick="this.textContent='r11log:'+document.getElementById('r11-exact8-log').textContent;">八层核对</button>
                    <span id="r11-exact8-log">r11:clean</span>
                    <button id="r8-offscreen-check" type="button" onclick="this.textContent='olog:'+document.getElementById('r8-offscreen-log').textContent;">离屏核对</button>
                    <div id="status">clicks:0</div>
                  </div>
                  <div id="pad-zone" style="flex:1;margin-top:20px;background:#e8f0fe;" onclick="window.__padClicks=(window.__padClicks||0)+1;document.getElementById('status').textContent='pad:'+window.__padClicks;"></div>
                  <div style="position:absolute;top:2400px;left:16px;">
                    <div id="r8-offscreen-host" role="button" tabindex="0" onclick="document.getElementById('r8-offscreen-log').textContent='r8-offscreen-fired';" style="width:160px;height:40px;display:flex;align-items:center;justify-content:center;">
                      <span id="r8-offscreen-child" aria-labelledby="r8-hidden-danger" style="display:inline-block;width:120px;height:28px;line-height:28px;text-align:center;">图标</span>
                    </div>
                    <span id="r8-hidden-danger" style="display:none;">删除账户</span>
                    <span id="r8-offscreen-log">r8-offscreen:clean</span>
                  </div>
                  <script>
                    (() => {
                      const shBtn = document.getElementById('r8-shadow-host-btn');
                      if (shBtn && shBtn.attachShadow) {
                        const sr = shBtn.attachShadow({ mode: 'open' });
                        const sp = document.createElement('span');
                        sp.id = 'r8-shadow-inner';
                        sp.style.cssText = 'display:inline-block;width:90px;height:20px;';
                        sp.textContent = 'Shadow查看';
                        sr.appendChild(sp);
                      }
                      const deepBtn = document.getElementById('r8-deep-shadow-btn');
                      if (deepBtn && deepBtn.attachShadow) {
                        let cur = deepBtn;
                        for (let i = 0; i < 9; i++) {
                          const sr = cur.attachShadow({ mode: 'open' });
                          const next = document.createElement('div');
                          next.textContent = i === 8 ? '深层文本' : '';
                          sr.appendChild(next);
                          cur = next;
                        }
                      }
                      const r9DisHost = document.getElementById('r9-slot-disabled-host');
                      if (r9DisHost && r9DisHost.attachShadow) {
                        const srDis = r9DisHost.attachShadow({ mode: 'open' });
                        const disWrap = document.createElement('div');
                        disWrap.setAttribute('aria-disabled', 'true');
                        disWrap.appendChild(document.createElement('slot'));
                        srDis.appendChild(disWrap);
                      }
                      const r9DangerHost = document.getElementById('r9-slot-danger-host');
                      if (r9DangerHost && r9DangerHost.attachShadow) {
                        const srDanger = r9DangerHost.attachShadow({ mode: 'open' });
                        const ownerDiv = document.createElement('div');
                        ownerDiv.setAttribute('role', 'button');
                        ownerDiv.setAttribute('aria-label', '删除账户');
                        ownerDiv.appendChild(document.createElement('slot'));
                        srDanger.appendChild(ownerDiv);
                        window.__r9ShadowOwner = ownerDiv;
                      }
                      const r9LabelHost = document.getElementById('r9-slot-label-host');
                      if (r9LabelHost && r9LabelHost.attachShadow) {
                        const srLabel = r9LabelHost.attachShadow({ mode: 'open' });
                        const lbl = document.createElement('label');
                        lbl.textContent = '删除账户 ';
                        lbl.appendChild(document.createElement('slot'));
                        srLabel.appendChild(lbl);
                      }
                      const r9DeepSlotHost = document.getElementById('r9-slot-deep-host');
                      if (r9DeepSlotHost && r9DeepSlotHost.attachShadow) {
                        let curHost = r9DeepSlotHost;
                        for (let i = 0; i < 9; i++) {
                          const sr = curHost.attachShadow({ mode: 'open' });
                          if (i < 8) {
                            const nextHost = document.createElement('div');
                            nextHost.appendChild(document.createElement('slot'));
                            sr.appendChild(nextHost);
                            curHost = nextHost;
                          } else {
                            sr.appendChild(document.createElement('slot'));
                          }
                        }
                      }
                      const r10Outer2 = document.getElementById('r10-outer2-host');
                      if (r10Outer2 && r10Outer2.attachShadow) {
                        const srA = r10Outer2.attachShadow({ mode: 'open' });
                        const innerHost = document.createElement('div');
                        innerHost.appendChild(document.createElement('slot'));
                        srA.appendChild(innerHost);
                        const srB = innerHost.attachShadow({ mode: 'open' });
                        srB.appendChild(document.createElement('slot'));
                      }
                      const r10Combo = document.getElementById('r10-shallow-slotted-combo-host');
                      if (r10Combo && r10Combo.attachShadow) {
                        let curC = r10Combo;
                        for (let i = 0; i < 7; i++) {
                          const srC = curC.attachShadow({ mode: 'open' });
                          const nextC = document.createElement('div');
                          nextC.textContent = i === 6 ? '组合深层文本' : '';
                          srC.appendChild(nextC);
                          curC = nextC;
                        }
                      }
                      const r10PwdHost = document.getElementById('r10-slot-pwd-host');
                      if (r10PwdHost && r10PwdHost.attachShadow) {
                        const srPwd = r10PwdHost.attachShadow({ mode: 'open' });
                        const pwdLbl = document.createElement('label');
                        pwdLbl.textContent = '密码容器 ';
                        pwdLbl.appendChild(document.createElement('slot'));
                        srPwd.appendChild(pwdLbl);
                      }
                      const r11SharedHost = document.getElementById('r11-shared-shallow-deep-host');
                      if (r11SharedHost && r11SharedHost.attachShadow) {
                        let curHost11 = r11SharedHost;
                        for (let i = 0; i < 3; i++) {
                          const sr11 = curHost11.attachShadow({ mode: 'open' });
                          if (i < 2) {
                            const nextHost11 = document.createElement('div');
                            nextHost11.style.cssText = 'display:block;width:100%;height:100%;';
                            nextHost11.appendChild(document.createElement('slot'));
                            sr11.appendChild(nextHost11);
                            curHost11 = nextHost11;
                          } else {
                            sr11.appendChild(document.createElement('slot'));
                          }
                        }
                      }
                      const r11SharedSub = document.getElementById('r11-shared-sub');
                      if (r11SharedSub && r11SharedSub.attachShadow) {
                        let curSub11 = r11SharedSub;
                        for (let i = 0; i < 5; i++) {
                          const srSub11 = curSub11.attachShadow({ mode: 'open' });
                          const nextSub11 = document.createElement('div');
                          nextSub11.style.cssText = 'display:block;width:100%;height:100%;';
                          if (i === 4) {
                            nextSub11.textContent = '浅深嵌套';
                          }
                          srSub11.appendChild(nextSub11);
                          curSub11 = nextSub11;
                        }
                      }
                      const r11Exact8Btn = document.getElementById('r11-exact8-shadow-btn');
                      if (r11Exact8Btn && r11Exact8Btn.attachShadow) {
                        let cur8 = r11Exact8Btn;
                        for (let i = 0; i < 8; i++) {
                          const sr8 = cur8.attachShadow({ mode: 'open' });
                          const next8 = document.createElement('div');
                          next8.style.cssText = 'display:block;width:100%;height:100%;line-height:22px;text-align:center;';
                          if (i === 7) {
                            next8.textContent = '八层放行';
                          }
                          sr8.appendChild(next8);
                          cur8 = next8;
                        }
                      }
                    })();
                  </script>
                </body>
                </html>
                """;
                byte[] bytes = Encoding.UTF8.GetBytes(html);
                ctx.Response.ContentType = "text/html; charset=utf-8";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes, ct).ConfigureAwait(false);
                ctx.Response.Close();
            }
        }

        private static int AllocatePort()
        {
            using var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            return ((IPEndPoint)socket.LocalEndpoint).Port;
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try
            {
                _listener.Stop();
                _listener.Close();
            }
            catch
            {
            }

            try
            {
                await _loopTask.ConfigureAwait(false);
            }
            catch
            {
            }

            _cts.Dispose();
        }
    }
}
