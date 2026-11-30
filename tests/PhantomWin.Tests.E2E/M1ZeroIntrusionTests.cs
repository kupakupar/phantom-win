using Xunit;
using Xunit.Abstractions;

namespace PhantomWin.Tests.E2E;

[Collection(E2ETestCollection.Name)]
public sealed class M1ZeroIntrusionTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "ZeroIntrusion")]
    public async Task T13_ZeroIntrusion_SentinelEventsAndGuardClean_AcrossObserveAndAct()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe"));

        bool isDefaultDesktop = sandbox.IsInteractiveDefaultDesktop;
        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T13-Sentinel", captureEvents: true, ct: cts.Token);
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T13-Wpf", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T13-Wpf", ct: cts.Token);

        // 等待窗口初始化完毕再记录 Sentinel 失活基线
        await Task.Delay(300, cts.Token);
        int sentinelEventsBefore = sentinel.ReadEvents().Count;

        McpObserveResponse obs = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        Assert.Equal("Ok", obs.Status);

        McpObservedElement input = obs.Snapshot!.RequireByName("输入框", "Edit");
        McpObservedElement chk = obs.Snapshot.RequireByName("启用选项", "CheckBox");
        McpObservedElement submit = obs.Snapshot.RequireByName("提交", "Button");

        McpActResponse act1 = await client.ActAsync(win.WindowRef, input.Ref, "SetText", value: "零侵入文本", ct: cts.Token);
        Assert.Equal("Ok", act1.Envelope.Status);
        Assert.Equal("Clean", act1.Guard);

        McpActResponse act2 = await client.ActAsync(win.WindowRef, chk.Ref, "Toggle", toggleState: true, ct: cts.Token);
        Assert.Equal("Ok", act2.Envelope.Status);
        Assert.Equal("Clean", act2.Guard);

        McpActResponse prompt = await client.ActAsync(win.WindowRef, submit.Ref, "Invoke", ct: cts.Token);
        Assert.Equal("ERR_CONFIRMATION_REQUIRED", prompt.Envelope.Reason);

        McpActResponse act3 = await client.ActAsync(
            win.WindowRef,
            submit.Ref,
            "Invoke",
            confirmToken: prompt.ConfirmToken,
            ct: cts.Token);
        Assert.Equal("Ok", act3.Envelope.Status);
        Assert.Equal("Clean", act3.Guard);

        // 等待超过 Guard 2s 尾窗后再核验迟到事件与 Sentinel 失活日志
        await Task.Delay(2200, cts.Token);

        foreach (string opId in new[] { act1.Envelope.OperationId, act2.Envelope.OperationId, act3.Envelope.OperationId })
        {
            McpOperationStatusResponse status = await client.OperationStatusAsync(opId, cts.Token);
            Assert.False(status.GlobalFrozen);
            Assert.DoesNotContain(
                status.LateGuardEvents,
                e => e.Kind is "ForegroundChanged" or "FocusChanged" or "ClipboardUpdated" or "SentinelDeactivated");
        }

        List<FixtureEventEntry> sentinelAfter = sentinel.ReadEvents();
        int sentinelDelta = sentinelAfter.Count - sentinelEventsBefore;
        Assert.Equal(0, sentinelDelta);

        output.WriteLine(
            $"[T13] Desktop={sandbox.CurrentDesktopName} (Default={isDefaultDesktop}), SentinelDeactivationsDelta={sentinelDelta}");
    }

    [Fact]
    [Trait("Category", "ZeroIntrusion")]
    public async Task T14_NegativeControl_FocusBounce_FreezesWrites_And_RecordsLearnedUnsafe()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Win32Raw.exe", allowUnverified: true));

        bool isDefaultDesktop = sandbox.IsInteractiveDefaultDesktop;

        // 使用 minimized 确保 Win32Raw/Button/Invoke 在 capabilities.json 中为 Admitted，必然真实派发从而触发 focus-bounce
        await using FixtureProcessSession win32 = await sandbox.StartFixtureAsync(
            "Win32Raw",
            "E2E-T14-FocusBounce",
            state: "minimized",
            behavior: "focus-bounce",
            ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Win32Raw.exe", "E2E-T14-FocusBounce", ct: cts.Token);
        McpObserveResponse obs = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        Assert.Equal("Ok", obs.Status);

        McpObservedElement submitBtn = obs.Snapshot!.RequireByName("提交", "Button");
        McpObservedElement editBox = obs.Snapshot.RequireEditableInput();

        McpActResponse prompt = await client.ActAsync(win.WindowRef, submitBtn.Ref, "Invoke", ct: cts.Token);
        Assert.Equal("ERR_CONFIRMATION_REQUIRED", prompt.Envelope.Reason);

        McpActResponse bounceInvoke = await client.ActAsync(
            win.WindowRef,
            submitBtn.Ref,
            "Invoke",
            confirmToken: prompt.ConfirmToken,
            ct: cts.Token);
        Assert.True(bounceInvoke.Dispatched);

        // focus-bounce 内含 60ms 异步回弹，等待 Guard 尾窗与熔断落盘
        await Task.Delay(2200, cts.Token);

        McpOperationStatusResponse opStatus = await client.OperationStatusAsync(bounceInvoke.Envelope.OperationId, cts.Token);
        bool intrusionDetected =
            string.Equals(bounceInvoke.Guard, "Violated", StringComparison.OrdinalIgnoreCase) ||
            bounceInvoke.GuardEvents.Any(e => e.Kind is "ForegroundChanged" or "FocusChanged") ||
            opStatus.LateGuardEvents.Any(e => e.Kind is "ForegroundChanged" or "FocusChanged");

        if (isDefaultDesktop)
        {
            Assert.True(
                intrusionDetected,
                $"在真实 Default 桌面下 focus-bounce 必须触发 Guard 违规事件 (guard={bounceInvoke.Guard}, late={opStatus.LateGuardEvents.Count})");
        }

        if (intrusionDetected)
        {
            // 触发入侵后，同一窗口的后续写操作必须被熔断器阻断并返回 ERR_WRITES_FROZEN
            McpActResponse frozenWrite = await client.ActAsync(
                win.WindowRef,
                editBox.Ref,
                "SetText",
                value: "must-be-frozen",
                ct: cts.Token);
            Assert.Equal("Rejected", frozenWrite.Envelope.Status);
            Assert.Equal("ERR_WRITES_FROZEN", frozenWrite.Envelope.Reason);
            Assert.False(frozenWrite.Dispatched);

            // inspect_window_profile 中必须记录该组合为 learnedUnsafe
            McpInspectProfileResponse profileAfter = await client.InspectWindowProfileAsync(win.WindowRef, cts.Token);
            Assert.NotNull(profileAfter.Profile);
            Assert.Contains(
                profileAfter.Profile!.LearnedUnsafe,
                k => string.Equals(k.Framework, "Win32Raw", StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(k.Action, "Invoke", StringComparison.OrdinalIgnoreCase));

            output.WriteLine(
                $"[T14] 捕获到 focus-bounce 入侵并触发 ERR_WRITES_FROZEN (Desktop={sandbox.CurrentDesktopName})。");
        }
        else
        {
            // exebox-* 隔离桌面可能拦截 SetForegroundWindow 导致 OS 未发出前景切换事件，诚实标注但不伪造结果
            output.WriteLine(
                $"[T14] 非 Default 桌面 ({sandbox.CurrentDesktopName}) 下 OS 抑制了前景切换事件，跳过强制冻结断言（Host 保持健康）。");
            McpObserveResponse stillAlive = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
            Assert.Equal("Ok", stillAlive.Status);
        }
    }
}
