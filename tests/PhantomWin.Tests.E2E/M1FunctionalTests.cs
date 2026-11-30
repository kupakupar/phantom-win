using System.Text.Json;
using Xunit;

namespace PhantomWin.Tests.E2E;

[Collection(E2ETestCollection.Name)]
public sealed class M1FunctionalTests
{
    private static readonly string[] HardDeniedExes =
    [
        "antigravity.exe",
        "phantomwin.host.exe",
        "phantomwin.worker.exe",
        "phantomwin.probe.exe",
        "taskmgr.exe",
        "1password.exe",
        "chrome.exe",
        "msedge.exe",
        "firefox.exe"
    ];

    [Fact]
    [Trait("Category", "M1")]
    public async Task T01_ListWindows_DefaultDenyAndUnauthMasking_And_InspectWindowProfile()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy([]);

        const string targetTitle = "E2E-T01-SecretTitle";
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync(
            "Wpf",
            targetTitle,
            ct: cts.Token);

        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        // 1. 显式不包含未授权窗口时隐藏未授权夹具，且硬黑名单进程绝不出现
        McpListWindowsResponse hiddenList = await client.ListWindowsAsync(includeUnauthorized: false, ct: cts.Token);
        Assert.DoesNotContain(hiddenList.Windows, w => string.Equals(w.ExeName, "Fixture.Wpf.exe", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(hiddenList.Windows, w => HardDeniedExes.Contains(w.ExeName, StringComparer.OrdinalIgnoreCase));

        // 2. 包含未授权窗口时：标题必须脱敏（null/空），且 filter 不得侧信道匹配隐藏标题
        McpListWindowsResponse leakedFilterCheck = await client.ListWindowsAsync(
            filter: targetTitle,
            includeUnauthorized: true,
            ct: cts.Token);
        Assert.Empty(leakedFilterCheck.Windows);

        McpListWindowsResponse unauthList = await client.ListWindowsAsync(
            filter: "Fixture.Wpf",
            includeUnauthorized: true,
            ct: cts.Token);
        Assert.DoesNotContain(unauthList.Windows, w => HardDeniedExes.Contains(w.ExeName, StringComparer.OrdinalIgnoreCase));

        McpWindowSummary unauthSummary = Assert.Single(unauthList.Windows, w =>
            string.Equals(w.ExeName, "Fixture.Wpf.exe", StringComparison.OrdinalIgnoreCase));
        Assert.False(unauthSummary.Authorized);
        Assert.True(string.IsNullOrEmpty(unauthSummary.Title), $"未授权窗口标题应脱敏，实际：{unauthSummary.Title}");

        // 3. inspect_window_profile 验证未授权窗口档案
        McpInspectProfileResponse unauthProfileResp = await client.InspectWindowProfileAsync(unauthSummary.WindowRef, cts.Token);
        Assert.NotNull(unauthProfileResp.Profile);
        Assert.Equal("Denied", unauthProfileResp.Profile!.AuthorizedScope);
        Assert.Equal("Wpf", unauthProfileResp.Profile.Framework);
        Assert.True(string.IsNullOrEmpty(unauthProfileResp.Profile.Title));
        Assert.False(unauthProfileResp.Profile.AllowCapture);
        Assert.False(unauthProfileResp.Profile.AllowUnverified);

        // 4. 更新 policy.json 授予 ReadWrite 后热重载生效，返回真实标题与准入档案
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe"));
        McpWindowSummary authSummary = await client.WaitForWindowAsync(
            "Fixture.Wpf.exe",
            titleSubstring: targetTitle,
            includeUnauthorized: false,
            ct: cts.Token);
        Assert.True(authSummary.Authorized);
        Assert.Contains(targetTitle, authSummary.Title, StringComparison.Ordinal);

        McpInspectProfileResponse authProfileResp = await client.InspectWindowProfileAsync(authSummary.WindowRef, cts.Token);
        Assert.NotNull(authProfileResp.Profile);
        Assert.Equal("ReadWrite", authProfileResp.Profile!.AuthorizedScope);
        Assert.Equal("Wpf", authProfileResp.Profile.Framework);
        Assert.Contains(targetTitle, authProfileResp.Profile.Title, StringComparison.Ordinal);
        Assert.NotEmpty(authProfileResp.Profile.AdmittedActions);
    }

    [Fact]
    [Trait("Category", "M1")]
    public async Task T02_Observe_DefaultMaxNodes150_And_PasswordMasked()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe"));

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T02-Sentinel", ct: cts.Token);
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T02-Wpf", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T02-Wpf", ct: cts.Token);
        McpObserveResponse obs = await client.ObserveAsync(win.WindowRef, ct: cts.Token);

        Assert.Equal("Ok", obs.Status);
        Assert.False(string.IsNullOrWhiteSpace(obs.UntrustedBanner));
        Assert.NotNull(obs.Snapshot);
        Assert.InRange(obs.Snapshot!.Elements.Count, 1, 150);

        // 密码框必须标明 isPassword=true 且 safeValuePreview=null，绝不回传明文密码
        McpObservedElement pwd = obs.Snapshot.RequireByName("密码框");
        Assert.True(pwd.IsPassword);
        Assert.Null(pwd.SafeValuePreview);
        Assert.DoesNotContain("P@ssw0rd", obs.RawJson.GetRawText(), StringComparison.Ordinal);

        // 验证显式 maxNodes 截断生效
        McpObserveResponse truncatedObs = await client.ObserveAsync(win.WindowRef, maxNodes: 5, ct: cts.Token);
        Assert.Equal("Ok", truncatedObs.Status);
        Assert.NotNull(truncatedObs.Snapshot);
        Assert.True(truncatedObs.Snapshot!.Elements.Count <= 5);
        Assert.True(truncatedObs.Snapshot.Truncated);
        Assert.True(truncatedObs.Snapshot.TotalVisited > 5);
    }

    [Fact]
    [Trait("Category", "M1")]
    public async Task T03_Wpf_FullSemanticLoop_SetText_Toggle_TwoStepConfirmInvoke_WaitFor()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe"));

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T03-Sentinel", ct: cts.Token);
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T03-Wpf", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T03-Wpf", ct: cts.Token);
        McpObserveResponse obs = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        Assert.Equal("Ok", obs.Status);
        Assert.NotNull(obs.Snapshot);

        McpObservedElement input = obs.Snapshot!.RequireByName("输入框", "Edit");
        McpObservedElement checkbox = obs.Snapshot.RequireByName("启用选项", "CheckBox");
        McpObservedElement submitBtn = obs.Snapshot.RequireByName("提交", "Button");

        // 1. SetText（含中文与 Emoji）
        const string textPayload = "PhantomWin后台输入🚀";
        McpActResponse setTextResp = await client.ActAsync(
            win.WindowRef,
            input.Ref,
            "SetText",
            value: textPayload,
            ct: cts.Token);
        Assert.Equal("Ok", setTextResp.Envelope.Status);
        Assert.True(setTextResp.Dispatched);
        Assert.True(setTextResp.Confirmed);
        Assert.Equal("Clean", setTextResp.Guard);

        McpObserveResponse obsAfterText = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        Assert.Equal("Ok", obsAfterText.Status);
        Assert.Equal(textPayload, obsAfterText.Snapshot!.RequireByName("输入框", "Edit").SafeValuePreview);

        // 2. Toggle 幂等设置开启
        McpActResponse toggleResp1 = await client.ActAsync(
            win.WindowRef,
            checkbox.Ref,
            "Toggle",
            toggleState: true,
            ct: cts.Token);
        Assert.Equal("Ok", toggleResp1.Envelope.Status);
        Assert.True(toggleResp1.Dispatched);
        Assert.True(toggleResp1.Confirmed);
        Assert.Equal("Clean", toggleResp1.Guard);

        McpActResponse toggleResp2 = await client.ActAsync(
            win.WindowRef,
            checkbox.Ref,
            "Toggle",
            toggleState: true,
            ct: cts.Token);
        Assert.Equal("Ok", toggleResp2.Envelope.Status);
        Assert.True(toggleResp2.Confirmed);

        // 3. Invoke("提交") 两步高危确认闭环
        McpActResponse unconfirmedInvoke = await client.ActAsync(
            win.WindowRef,
            submitBtn.Ref,
            "Invoke",
            ct: cts.Token);
        Assert.Equal("Rejected", unconfirmedInvoke.Envelope.Status);
        Assert.Equal("ERR_CONFIRMATION_REQUIRED", unconfirmedInvoke.Envelope.Reason);
        Assert.False(unconfirmedInvoke.Dispatched);
        Assert.False(string.IsNullOrWhiteSpace(unconfirmedInvoke.ConfirmToken));

        McpActResponse confirmedInvoke = await client.ActAsync(
            win.WindowRef,
            submitBtn.Ref,
            "Invoke",
            confirmToken: unconfirmedInvoke.ConfirmToken,
            ct: cts.Token);
        Assert.Equal("Ok", confirmedInvoke.Envelope.Status);
        Assert.True(confirmedInvoke.Dispatched);
        Assert.True(confirmedInvoke.Confirmed);
        Assert.Equal("Clean", confirmedInvoke.Guard);

        // 4. wait_for 验证计数器文本变化为 count:1
        McpWaitForResponse waitResp = await client.WaitForAsync(
            win.WindowRef,
            "TextContains",
            expectedValue: "count:1",
            timeoutMs: 3000,
            ct: cts.Token);
        Assert.Equal("Ok", waitResp.Status);
        Assert.NotNull(waitResp.Result);
        Assert.True(waitResp.Result!.Matched);
    }

    [Fact]
    [Trait("Category", "M1")]
    public async Task T04_WinForms_And_Win32Raw_BackgroundOperations_And_Minimized()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(
            E2ETestSandbox.AllowReadWrite("Fixture.WinForms.exe"),
            E2ETestSandbox.AllowReadWrite("Fixture.Win32Raw.exe"));

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T04-Sentinel", ct: cts.Token);
        await using FixtureProcessSession winForms = await sandbox.StartFixtureAsync("WinForms", "E2E-T04-WinForms", ct: cts.Token);
        await using FixtureProcessSession win32Occluded = await sandbox.StartFixtureAsync("Win32Raw", "E2E-T04-Win32Occluded", ct: cts.Token);
        await using FixtureProcessSession win32Minimized = await sandbox.StartFixtureAsync(
            "Win32Raw",
            "E2E-T04-Win32Minimized",
            state: "minimized",
            ct: cts.Token);

        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        // Part A: WinForms 遮挡状态（SetText / Toggle / Confirm+Invoke）
        McpWindowSummary wfWin = await client.WaitForWindowAsync("Fixture.WinForms.exe", "E2E-T04-WinForms", ct: cts.Token);
        McpObserveResponse wfObs = await client.ObserveAsync(wfWin.WindowRef, ct: cts.Token);
        Assert.Equal("Ok", wfObs.Status);

        McpObservedElement wfInput = wfObs.Snapshot!.RequireByName("输入框", "Edit");
        McpObservedElement wfChk = wfObs.Snapshot.RequireByName("启用选项", "CheckBox");
        McpObservedElement wfSubmit = wfObs.Snapshot.RequireByName("提交", "Button");

        McpActResponse wfSetText = await client.ActAsync(wfWin.WindowRef, wfInput.Ref, "SetText", value: "WinForms后台🚀", ct: cts.Token);
        Assert.Equal("Ok", wfSetText.Envelope.Status);
        Assert.True(wfSetText.Confirmed);
        Assert.Equal("Clean", wfSetText.Guard);

        McpActResponse wfToggle = await client.ActAsync(wfWin.WindowRef, wfChk.Ref, "Toggle", toggleState: true, ct: cts.Token);
        Assert.Equal("Ok", wfToggle.Envelope.Status);
        Assert.True(wfToggle.Confirmed);
        Assert.Equal("Clean", wfToggle.Guard);

        McpActResponse wfNeedConfirm = await client.ActAsync(wfWin.WindowRef, wfSubmit.Ref, "Invoke", ct: cts.Token);
        Assert.Equal("Rejected", wfNeedConfirm.Envelope.Status);
        Assert.Equal("ERR_CONFIRMATION_REQUIRED", wfNeedConfirm.Envelope.Reason);
        Assert.False(string.IsNullOrWhiteSpace(wfNeedConfirm.ConfirmToken));

        McpActResponse wfInvoke = await client.ActAsync(
            wfWin.WindowRef,
            wfSubmit.Ref,
            "Invoke",
            confirmToken: wfNeedConfirm.ConfirmToken,
            ct: cts.Token);
        Assert.Equal("Ok", wfInvoke.Envelope.Status);
        Assert.True(wfInvoke.Confirmed);
        Assert.Equal("Clean", wfInvoke.Guard);

        McpWaitForResponse wfWait = await client.WaitForAsync(wfWin.WindowRef, "TextContains", expectedValue: "count:1", timeoutMs: 3000, ct: cts.Token);
        Assert.True(wfWait.Result?.Matched == true);

        // Part B: Win32Raw 遮挡状态（Edit/SetText 与 ComboBox/Expand 均在 capabilities.json 中 Admitted）
        McpWindowSummary w32Occ = await client.WaitForWindowAsync("Fixture.Win32Raw.exe", "E2E-T04-Win32Occluded", ct: cts.Token);
        McpObserveResponse w32OccObs = await client.ObserveAsync(w32Occ.WindowRef, ct: cts.Token);
        Assert.Equal("Ok", w32OccObs.Status);

        McpObservedElement w32OccEdit = w32OccObs.Snapshot!.RequireEditableInput();
        McpActResponse w32OccSetText = await client.ActAsync(
            w32Occ.WindowRef,
            w32OccEdit.Ref,
            "SetText",
            value: "Win32遮挡文本",
            ct: cts.Token);
        Assert.Equal("Ok", w32OccSetText.Envelope.Status);
        Assert.True(w32OccSetText.Confirmed);
        Assert.Equal("Clean", w32OccSetText.Guard);

        // Part C: Win32Raw 最小化状态（SetText / Toggle / Confirm+Invoke 全部 Admitted）
        McpWindowSummary w32Min = await client.WaitForWindowAsync("Fixture.Win32Raw.exe", "E2E-T04-Win32Minimized", ct: cts.Token);
        McpInspectProfileResponse w32MinProfile = await client.InspectWindowProfileAsync(w32Min.WindowRef, cts.Token);
        Assert.Equal("Minimized", w32MinProfile.Profile?.State);

        McpObserveResponse w32MinObs = await client.ObserveAsync(w32Min.WindowRef, ct: cts.Token);
        Assert.Equal("Ok", w32MinObs.Status);

        McpObservedElement w32MinEdit = w32MinObs.Snapshot!.RequireEditableInput();
        McpObservedElement w32MinChk = w32MinObs.Snapshot.RequireByName("启用选项", "CheckBox");
        McpObservedElement w32MinSubmit = w32MinObs.Snapshot.RequireByName("提交", "Button");

        McpActResponse w32MinSetText = await client.ActAsync(
            w32Min.WindowRef,
            w32MinEdit.Ref,
            "SetText",
            value: "Win32最小化文本",
            ct: cts.Token);
        Assert.Equal("Ok", w32MinSetText.Envelope.Status);
        Assert.True(w32MinSetText.Confirmed);
        Assert.Equal("Clean", w32MinSetText.Guard);

        McpActResponse w32MinToggle = await client.ActAsync(
            w32Min.WindowRef,
            w32MinChk.Ref,
            "Toggle",
            toggleState: true,
            ct: cts.Token);
        Assert.Equal("Ok", w32MinToggle.Envelope.Status);
        Assert.True(w32MinToggle.Confirmed);
        Assert.True(
            string.Equals("Clean", w32MinToggle.Guard, StringComparison.Ordinal),
            $"预期 Guard=Clean，实际={w32MinToggle.Guard}; events=[{string.Join(", ", w32MinToggle.GuardEvents.Select(e => $"{e.Kind}(pid={e.Pid},hwnd=0x{e.Hwnd:X},proc={e.ProcessName},detail={e.Detail})"))}]");

        McpActResponse w32MinNeedConfirm = await client.ActAsync(w32Min.WindowRef, w32MinSubmit.Ref, "Invoke", ct: cts.Token);
        Assert.Equal("Rejected", w32MinNeedConfirm.Envelope.Status);
        Assert.Equal("ERR_CONFIRMATION_REQUIRED", w32MinNeedConfirm.Envelope.Reason);
        Assert.False(string.IsNullOrWhiteSpace(w32MinNeedConfirm.ConfirmToken));

        McpActResponse w32MinInvoke = await client.ActAsync(
            w32Min.WindowRef,
            w32MinSubmit.Ref,
            "Invoke",
            confirmToken: w32MinNeedConfirm.ConfirmToken,
            ct: cts.Token);
        Assert.Equal("Ok", w32MinInvoke.Envelope.Status);
        Assert.True(w32MinInvoke.Confirmed);
        Assert.Equal("Clean", w32MinInvoke.Guard);

        McpWaitForResponse w32MinWait = await client.WaitForAsync(
            w32Min.WindowRef,
            "TextContains",
            expectedValue: "count:1",
            timeoutMs: 3000,
            ct: cts.Token);
        Assert.True(w32MinWait.Result?.Matched == true);
    }

    [Fact]
    [Trait("Category", "M1")]
    public async Task T05_SensitivePasswordTarget_UnconditionallyBlocked()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe", allowUnverified: true));

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T05-Sentinel", ct: cts.Token);
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T05-Wpf", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T05-Wpf", ct: cts.Token);
        McpObserveResponse obs = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        Assert.Equal("Ok", obs.Status);

        McpObservedElement pwd = obs.Snapshot!.RequirePasswordInput();
        Assert.True(pwd.IsPassword);

        McpActResponse blocked = await client.ActAsync(
            win.WindowRef,
            pwd.Ref,
            "SetText",
            value: "should-never-write",
            ct: cts.Token);

        Assert.Equal("Rejected", blocked.Envelope.Status);
        Assert.Equal("ERR_SENSITIVE_TARGET", blocked.Envelope.Reason);
        Assert.False(blocked.Dispatched);
        Assert.False(blocked.Confirmed);
    }

    [Fact]
    [Trait("Category", "M1")]
    public async Task T06_ReadOnlyPolicyScope_ObserveAllowed_ActRejected()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadOnly("Fixture.Wpf.exe"));

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T06-Sentinel", ct: cts.Token);
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T06-Wpf", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T06-Wpf", ct: cts.Token);
        McpInspectProfileResponse profile = await client.InspectWindowProfileAsync(win.WindowRef, cts.Token);
        Assert.Equal("ReadOnly", profile.Profile?.AuthorizedScope);

        McpObserveResponse obs = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        Assert.Equal("Ok", obs.Status);
        McpObservedElement input = obs.Snapshot!.RequireByName("输入框", "Edit");

        McpWaitForResponse waitOk = await client.WaitForAsync(
            win.WindowRef,
            "TextContains",
            expectedValue: "count:0",
            timeoutMs: 2000,
            ct: cts.Token);
        Assert.Equal("Ok", waitOk.Status);
        Assert.True(waitOk.Result?.Matched == true);

        McpActResponse actRejected = await client.ActAsync(
            win.WindowRef,
            input.Ref,
            "SetText",
            value: "readonly-blocked",
            ct: cts.Token);

        Assert.Equal("Rejected", actRejected.Envelope.Status);
        Assert.Equal("ERR_NOT_AUTHORIZED", actRejected.Envelope.Reason);
        Assert.False(actRejected.Dispatched);
    }

    [Fact]
    [Trait("Category", "M1")]
    public async Task T07_StaleTargetAndClosedWindow_RejectedBeforeDispatch()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe"));

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T07-Sentinel", ct: cts.Token);
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T07-Wpf", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T07-Wpf", ct: cts.Token);
        McpObserveResponse obs = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        Assert.Equal("Ok", obs.Status);
        McpObservedElement input = obs.Snapshot!.RequireByName("输入框", "Edit");

        // 1. 过期/不存在的快照元素引用 s999:e1 -> ERR_STALE_TARGET
        McpActResponse staleTargetResp = await client.ActAsync(
            win.WindowRef,
            "s999:e1",
            "SetText",
            value: "stale-test",
            ct: cts.Token);
        Assert.Equal("Rejected", staleTargetResp.Envelope.Status);
        Assert.Equal("ERR_STALE_TARGET", staleTargetResp.Envelope.Reason);
        Assert.False(staleTargetResp.Dispatched);

        // 2. 关闭夹具窗口后再次 observe / act -> ERR_STALE_WINDOW 或 ERR_WINDOW_NOT_FOUND
        await wpf.StopAndWaitAsync();

        McpObserveResponse staleWinObs = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        Assert.True(
            staleWinObs.Status is "Rejected" or "Failed",
            $"已关闭窗口 observe 预期 Rejected/Failed，实际：{staleWinObs.Status}");
        Assert.True(
            staleWinObs.Reason is "ERR_STALE_WINDOW" or "ERR_WINDOW_NOT_FOUND",
            $"已关闭窗口 observe 预期 ERR_STALE_WINDOW/ERR_WINDOW_NOT_FOUND，实际：{staleWinObs.Reason}");

        McpActResponse staleWinAct = await client.ActAsync(
            win.WindowRef,
            input.Ref,
            "SetText",
            value: "after-close",
            ct: cts.Token);
        Assert.True(
            staleWinAct.Envelope.Status is "Rejected" or "Failed",
            $"已关闭窗口 act 预期 Rejected/Failed，实际：{staleWinAct.Envelope.Status}");
        Assert.True(
            staleWinAct.Envelope.Reason is "ERR_STALE_WINDOW" or "ERR_WINDOW_NOT_FOUND",
            $"已关闭窗口 act 预期 ERR_STALE_WINDOW/ERR_WINDOW_NOT_FOUND，实际：{staleWinAct.Envelope.Reason}");
        Assert.False(staleWinAct.Dispatched);
    }

    [Fact]
    [Trait("Category", "M1")]
    public async Task T08_ConfirmToken_SingleUse_AntiReplay_And_CrossBindingRejection()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe"));

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T08-Sentinel", ct: cts.Token);
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T08-Wpf", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T08-Wpf", ct: cts.Token);
        McpObserveResponse obs = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        Assert.Equal("Ok", obs.Status);

        McpObservedElement submitBtn = obs.Snapshot!.RequireByName("提交", "Button");
        McpObservedElement deleteBtn = obs.Snapshot.RequireByName("删除", "Button");

        // 请求确认令牌（绑定 submitBtn + Invoke）
        McpActResponse firstPrompt = await client.ActAsync(win.WindowRef, submitBtn.Ref, "Invoke", ct: cts.Token);
        Assert.Equal("Rejected", firstPrompt.Envelope.Status);
        Assert.Equal("ERR_CONFIRMATION_REQUIRED", firstPrompt.Envelope.Reason);
        string token = firstPrompt.ConfirmToken ?? throw new InvalidOperationException("缺少 confirmToken");

        // 1. 跨 elementRef（拿提交按钮的令牌去点删除按钮）必须拒绝且不执行删除
        McpActResponse crossElem = await client.ActAsync(
            win.WindowRef,
            deleteBtn.Ref,
            "Invoke",
            confirmToken: token,
            ct: cts.Token);
        Assert.Equal("Rejected", crossElem.Envelope.Status);
        Assert.Equal("ERR_CONFIRMATION_REQUIRED", crossElem.Envelope.Reason);
        Assert.False(crossElem.Dispatched);

        // 2. 跨 action（拿 Invoke 令牌去调用 Toggle/SetText）必须拒绝
        McpActResponse crossAction = await client.ActAsync(
            win.WindowRef,
            submitBtn.Ref,
            "Toggle",
            toggleState: true,
            confirmToken: token,
            ct: cts.Token);
        Assert.Equal("Rejected", crossAction.Envelope.Status);
        Assert.False(crossAction.Dispatched);

        // 3. 原绑定组合消费令牌成功执行
        McpActResponse validExec = await client.ActAsync(
            win.WindowRef,
            submitBtn.Ref,
            "Invoke",
            confirmToken: token,
            ct: cts.Token);
        Assert.Equal("Ok", validExec.Envelope.Status);
        Assert.True(validExec.Dispatched);
        Assert.True(validExec.Confirmed);

        // 4. 同一令牌重放必须被拒绝，且计数不再次增加
        McpActResponse replay = await client.ActAsync(
            win.WindowRef,
            submitBtn.Ref,
            "Invoke",
            confirmToken: token,
            ct: cts.Token);
        Assert.Equal("Rejected", replay.Envelope.Status);
        Assert.Equal("ERR_CONFIRMATION_REQUIRED", replay.Envelope.Reason);
        Assert.False(replay.Dispatched);

        McpObserveResponse obsAfter = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        Assert.Contains(obsAfter.Snapshot!.Elements, e => e.Name == "count:1");
        Assert.Contains(obsAfter.Snapshot.Elements, e => e.Name == "action:ready");
    }

    [Fact]
    [Trait("Category", "M1")]
    public async Task T09_IdempotencyKey_ReusesLedgerResult_WithoutReExecutingAction()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe"));

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T09-Sentinel", ct: cts.Token);
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T09-Wpf", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T09-Wpf", ct: cts.Token);
        McpObserveResponse obs = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        Assert.Equal("Ok", obs.Status);

        McpObservedElement input = obs.Snapshot!.RequireByName("输入框", "Edit");
        McpObservedElement submitBtn = obs.Snapshot.RequireByName("提交", "Button");

        // 1. 安全写操作幂等复用
        string safeKey = $"idem-safe-{Guid.NewGuid():N}";
        McpActResponse safe1 = await client.ActAsync(
            win.WindowRef,
            input.Ref,
            "SetText",
            value: "IdemText-1",
            idempotencyKey: safeKey,
            ct: cts.Token);
        Assert.Equal("Ok", safe1.Envelope.Status);
        Assert.True(safe1.Confirmed);

        McpActResponse safe2 = await client.ActAsync(
            win.WindowRef,
            input.Ref,
            "SetText",
            value: "IdemText-1",
            idempotencyKey: safeKey,
            ct: cts.Token);
        Assert.Equal("Ok", safe2.Envelope.Status);
        Assert.Equal(safe1.Envelope.OperationId, safe2.Envelope.OperationId);

        // 2. 已确认高危动作幂等复用：连续两次带同一 idempotencyKey 调用，计数器只能 +1
        McpActResponse prompt = await client.ActAsync(win.WindowRef, submitBtn.Ref, "Invoke", ct: cts.Token);
        Assert.Equal("ERR_CONFIRMATION_REQUIRED", prompt.Envelope.Reason);
        string confirmToken = prompt.ConfirmToken ?? throw new InvalidOperationException("缺少 confirmToken");

        string invokeKey = $"idem-invoke-{Guid.NewGuid():N}";
        McpActResponse invoke1 = await client.ActAsync(
            win.WindowRef,
            submitBtn.Ref,
            "Invoke",
            confirmToken: confirmToken,
            idempotencyKey: invokeKey,
            ct: cts.Token);
        Assert.Equal("Ok", invoke1.Envelope.Status);
        Assert.True(invoke1.Dispatched);
        Assert.True(invoke1.Confirmed);

        McpActResponse invoke2 = await client.ActAsync(
            win.WindowRef,
            submitBtn.Ref,
            "Invoke",
            confirmToken: confirmToken,
            idempotencyKey: invokeKey,
            ct: cts.Token);
        Assert.Equal("Ok", invoke2.Envelope.Status);
        Assert.Equal(invoke1.Envelope.OperationId, invoke2.Envelope.OperationId);

        McpObserveResponse afterObs = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        Assert.Contains(afterObs.Snapshot!.Elements, e => e.Name == "count:1");
        Assert.DoesNotContain(afterObs.Snapshot.Elements, e => e.Name == "count:2");
    }

    [Fact]
    [Trait("Category", "M1")]
    public async Task T10_RejectedOrUnverifiedCombination_DeniedWhenAllowUnverifiedFalse()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.WinForms.exe", allowUnverified: false));

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T10-Sentinel", ct: cts.Token);
        await using FixtureProcessSession winForms = await sandbox.StartFixtureAsync("WinForms", "E2E-T10-WinForms", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.WinForms.exe", "E2E-T10-WinForms", ct: cts.Token);
        McpObserveResponse obs = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        Assert.Equal("Ok", obs.Status);

        // 1. capabilities.json 中显式 Rejected 的组合：WinForms / ListItem / Select / Occluded
        McpObservedElement listItem = obs.Snapshot!.RequireByName("项目2", "ListItem");
        McpActResponse rejectedCombo = await client.ActAsync(
            win.WindowRef,
            listItem.Ref,
            "Select",
            ct: cts.Token);
        Assert.Equal("Rejected", rejectedCombo.Envelope.Status);
        Assert.True(
            rejectedCombo.Envelope.Reason is "ERR_UNSUPPORTED_BACKGROUND" or "ERR_UNVERIFIED_COMBINATION",
            $"预期 ERR_UNSUPPORTED_BACKGROUND 或 ERR_UNVERIFIED_COMBINATION，实际：{rejectedCombo.Envelope.Reason}");
        Assert.False(rejectedCombo.Dispatched);

        // 2. capabilities.json 中未收录的 Unverified 组合：ScrollIntoView
        McpObservedElement input = obs.Snapshot.RequireByName("输入框", "Edit");
        McpActResponse unverifiedCombo = await client.ActAsync(
            win.WindowRef,
            input.Ref,
            "ScrollIntoView",
            ct: cts.Token);
        Assert.Equal("Rejected", unverifiedCombo.Envelope.Status);
        Assert.True(
            unverifiedCombo.Envelope.Reason is "ERR_UNVERIFIED_COMBINATION" or "ERR_UNSUPPORTED_BACKGROUND",
            $"预期 ERR_UNVERIFIED_COMBINATION 或 ERR_UNSUPPORTED_BACKGROUND，实际：{unverifiedCombo.Envelope.Reason}");
        Assert.False(unverifiedCombo.Dispatched);
    }
}
