using System.Text.Json;
using PhantomWin.Policy;
using Xunit;
using Xunit.Abstractions;

namespace PhantomWin.Tests.E2E;

[Collection(E2ETestCollection.Name)]
public sealed class V3PermissiveAndLaunchE2ETests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "V3")]
    public async Task V301_PermissiveMode_AutoAuthorizes_SkipsDefaultConfirm_AndLaunchAppReuseWorks()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();

        // 写入空规则的 permissive 个人直通策略（无需逐个登记 Fixture.Wpf.exe）
        var permissiveDoc = new PolicyDocument
        {
            SchemaVersion = "1.0",
            Mode = "permissive",
            AllowFocusFallback = true,
            DisableConfirmPrompts = true,
            DisableGuardFreeze = true,
            Rules = []
        };
        File.WriteAllText(sandbox.PolicyPath, JsonSerializer.Serialize(permissiveDoc, PolicyJsonContext.Default.PolicyDocument));
        File.SetLastWriteTimeUtc(sandbox.PolicyPath, DateTime.UtcNow.AddSeconds(1));

        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync(
            "Wpf",
            "E2E-V301-PermissiveWpf",
            state: "minimized",
            ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        // 1. launch_app(reuseExisting=true) 在空 rules 下一步找到并复用该窗口
        JsonElement launchJson = await client.CallToolJsonAsync(
            "launch_app",
            new Dictionary<string, object?>
            {
                ["target"] = "Fixture.Wpf.exe",
                ["windowFilter"] = "E2E-V301-PermissiveWpf",
                ["reuseExisting"] = true,
                ["waitForWindow"] = true
            },
            allowToolError: false,
            ct: cts.Token);

        Assert.Equal("Ok", launchJson.GetProperty("status").GetString());
        Assert.True(launchJson.GetProperty("reusedExisting").GetBoolean());
        string windowRef = launchJson.GetProperty("windowRef").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(windowRef));

        // 2. run_flow 直接点击默认高危词“删除”按钮，permissive 模式下无需二次 confirmToken 弹窗一步直达
        string stepsJson = JsonSerializer.Serialize(new object[]
        {
            new { kind = "find_and_act", query = "输入框", controlType = "Edit", action = "SetText", value = "v3-fast" },
            new { kind = "find_and_act", query = "删除", controlType = "Button", action = "Invoke" }
        });
        JsonElement flowJson = await client.CallToolJsonAsync(
            "run_flow",
            new Dictionary<string, object?>
            {
                ["windowRef"] = windowRef,
                ["stepsJson"] = stepsJson
            },
            allowToolError: false,
            ct: cts.Token);

        Assert.Equal("Ok", flowJson.GetProperty("status").GetString());
        Assert.Equal(2, flowJson.GetProperty("completedSteps").GetInt32());

        McpObserveResponse obs = await client.ObserveAsync(windowRef, mode: "tree", ct: cts.Token);
        Assert.Contains(obs.Snapshot!.Elements, e => e.AutomationId == "TxtInput" && e.SafeValuePreview == "v3-fast");
        Assert.Contains(obs.Snapshot.Elements, e => e.AutomationId == "TxtActionStatus" && e.Name == "action:deleted");
        output.WriteLine("[V301] permissive 模式自动放行、launch_app 复用及免冗余确认一步执行全部验证通过。");
    }

    [Fact]
    [Trait("Category", "V3")]
    public async Task V302_StrictMode_LaunchAppAndDirectAdapter_StillRejectedByDefault()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe"));

        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync(
            "Wpf",
            "E2E-V302-StrictWpf",
            state: "minimized",
            ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-V302-StrictWpf", ct: cts.Token);

        // 严格模式下未授权进程调用 launch_app -> ERR_NOT_AUTHORIZED
        JsonElement deniedLaunch = await client.CallToolJsonAsync(
            "launch_app",
            new Dictionary<string, object?>
            {
                ["target"] = "notepad.exe",
                ["waitForWindow"] = false
            },
            allowToolError: true,
            ct: cts.Token);
        Assert.Equal("Rejected", deniedLaunch.GetProperty("status").GetString());
        Assert.Equal("ERR_NOT_AUTHORIZED", deniedLaunch.GetProperty("reason").GetString());

        // 严格模式下调用 PressKey / adapter=direct -> ERR_UNSUPPORTED_BACKGROUND
        McpActResponse deniedKey = await client.ActAsync(
            win.WindowRef,
            null,
            "PressKey",
            value: "Enter",
            ct: cts.Token);
        Assert.Equal("Rejected", deniedKey.Envelope.Status);
        Assert.Equal("ERR_UNSUPPORTED_BACKGROUND", deniedKey.Envelope.Reason);
        Assert.False(deniedKey.Dispatched);
        output.WriteLine("[V302] strict 模式下 launch_app 与 direct/PressKey 安全门禁验证通过。");
    }
}
