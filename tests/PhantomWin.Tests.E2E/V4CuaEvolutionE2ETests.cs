using System.Text.Json;
using PhantomWin.Policy;
using Xunit;
using Xunit.Abstractions;

namespace PhantomWin.Tests.E2E;

[Collection(E2ETestCollection.Name)]
public sealed class V4CuaEvolutionE2ETests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "V4")]
    public async Task V401_InteractiveOnlyTree_DeliveryModeBackground_AndV4ArgValidation()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();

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
            "E2E-V401-InteractiveAndBg",
            state: "minimized",
            ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-V401-InteractiveAndBg", ct: cts.Token);

        // 1. 对比完整 tree 与 interactiveOnly=true 精简交互树
        McpObserveResponse fullTree = await client.ObserveAsync(win.WindowRef, mode: "tree", ct: cts.Token);
        Assert.Equal("Ok", fullTree.Status);
        Assert.NotNull(fullTree.Snapshot);

        JsonElement interactiveJson = await client.CallToolJsonAsync(
            "observe",
            new Dictionary<string, object?>
            {
                ["windowRef"] = win.WindowRef,
                ["mode"] = "tree",
                ["interactiveOnly"] = true
            },
            allowToolError: false,
            ct: cts.Token);

        Assert.Equal("Ok", interactiveJson.GetProperty("status").GetString());
        JsonElement interactiveElements = interactiveJson.GetProperty("snapshot").GetProperty("elements");
        int fullCount = fullTree.Snapshot!.Elements.Count;
        int interactiveCount = interactiveElements.GetArrayLength();
        Assert.True(interactiveCount > 0, "interactiveOnly=true 必须保留可交互控件");
        Assert.True(interactiveCount <= fullCount, $"精简交互树节点数 ({interactiveCount}) 不应超过完整树 ({fullCount})");

        // 2. 即使在 permissive 模式下，显式 deliveryMode="background" 也必须严格拒绝需前景聚焦的 PressKey
        JsonElement bgDenied = await client.CallToolJsonAsync(
            "act",
            new Dictionary<string, object?>
            {
                ["windowRef"] = win.WindowRef,
                ["action"] = "PressKey",
                ["value"] = "Enter",
                ["deliveryMode"] = "background"
            },
            allowToolError: true,
            ct: cts.Token);

        Assert.Equal("Rejected", bgDenied.GetProperty("envelope").GetProperty("status").GetString());
        Assert.Equal("ERR_UNSUPPORTED_BACKGROUND", bgDenied.GetProperty("envelope").GetProperty("reason").GetString());
        Assert.False(bgDenied.GetProperty("dispatched").GetBoolean());

        // 3. 无效 V4 参数（deliveryMode / coordSpace / returnAfterImage / markId 缺失 frameId）必须明确拒收
        JsonElement badDelivery = await client.CallToolJsonAsync(
            "act",
            new Dictionary<string, object?>
            {
                ["windowRef"] = win.WindowRef,
                ["action"] = "Hover",
                ["deliveryMode"] = "invalid_mode"
            },
            allowToolError: true,
            ct: cts.Token);
        Assert.Equal("ERR_INVALID_ARGUMENT", badDelivery.GetProperty("envelope").GetProperty("reason").GetString());

        JsonElement missingMarkFrame = await client.CallToolJsonAsync(
            "act",
            new Dictionary<string, object?>
            {
                ["windowRef"] = win.WindowRef,
                ["action"] = "Click",
                ["markId"] = 1
            },
            allowToolError: true,
            ct: cts.Token);
        Assert.Equal("ERR_FRAME_STALE", missingMarkFrame.GetProperty("envelope").GetProperty("reason").GetString());

        output.WriteLine($"[V401] fullTree={fullCount} -> interactiveOnly={interactiveCount}, background 严格拒绝与参数校验全部通过。");
    }

    [Fact]
    [Trait("Category", "V4")]
    public async Task V402_RunFlow_WaitMs_BackgroundPipeline_AndBatchPreFlightPasswordHardBlock()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();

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
            "E2E-V402-WaitMsAndBatchGuard",
            state: "minimized",
            ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-V402-WaitMsAndBatchGuard", ct: cts.Token);

        McpObserveResponse obs = await client.ObserveAsync(win.WindowRef, mode: "tree", ct: cts.Token);
        Assert.Equal("Ok", obs.Status);
        McpObservedElement pwdBox = Assert.Single(obs.Snapshot!.Elements, e => e.IsPassword);

        // 1. 纯后台 UIA 流水线 + wait_ms 轻量停顿：focusSwitchCount 必须为 0
        string bgFlowJson = JsonSerializer.Serialize(new object[]
        {
            new { kind = "find_and_act", query = "输入框", controlType = "Edit", action = "SetText", value = "v4-bg-flow" },
            new { kind = "wait_ms", delayMs = 30 },
            new { kind = "find_and_act", query = "提交", controlType = "Button", action = "Invoke" }
        });

        JsonElement bgFlow = await client.CallToolJsonAsync(
            "run_flow",
            new Dictionary<string, object?>
            {
                ["windowRef"] = win.WindowRef,
                ["stepsJson"] = bgFlowJson
            },
            allowToolError: false,
            ct: cts.Token);

        Assert.Equal("Ok", bgFlow.GetProperty("status").GetString());
        Assert.Equal(3, bgFlow.GetProperty("completedSteps").GetInt32());
        Assert.Equal(0, bgFlow.GetProperty("focusSwitchCount").GetInt32());

        McpObserveResponse afterObs = await client.ObserveAsync(win.WindowRef, mode: "tree", ct: cts.Token);
        Assert.Contains(afterObs.Snapshot!.Elements, e => e.AutomationId == "TxtInput" && e.SafeValuePreview == "v4-bg-flow");

        // 2. 单次焦点批处理中任意一步命中密码框，必须在切前景前就被 ERR_SENSITIVE_TARGET 硬阻断
        string pwdBatchJson = JsonSerializer.Serialize(new object[]
        {
            new { kind = "act", elementRef = pwdBox.Ref, action = "SetText", value = "secret", adapter = "direct" },
            new { kind = "wait_ms", delayMs = 20 },
            new { kind = "act", action = "PressKey", value = "Enter" }
        });

        JsonElement pwdRejected = await client.CallToolJsonAsync(
            "run_flow",
            new Dictionary<string, object?>
            {
                ["windowRef"] = win.WindowRef,
                ["stepsJson"] = pwdBatchJson
            },
            allowToolError: true,
            ct: cts.Token);

        Assert.Equal("Rejected", pwdRejected.GetProperty("status").GetString());
        Assert.Equal("ERR_SENSITIVE_TARGET", pwdRejected.GetProperty("reason").GetString());
        Assert.Equal(0, pwdRejected.GetProperty("completedSteps").GetInt32());
        Assert.Equal(0, pwdRejected.GetProperty("focusSwitchCount").GetInt32());

        // 3. A-1 回归：optional switch_window 失败后必须隔离后续可选步骤，绝不误操作原 WPF 窗口上的控件
        string optionalSwitchIsolationJson = JsonSerializer.Serialize(new object[]
        {
            new { kind = "switch_window", windowFilter = "绝对不存在的通告弹窗_XYZ", timeoutMs = 100, optional = true },
            new { kind = "find_and_act", query = "提交", controlType = "Button", action = "Invoke", optional = true },
            new { kind = "switch_window", windowFilter = "E2E-V402-WaitMsAndBatchGuard", timeoutMs = 1000 },
            new { kind = "observe", mode = "tree", interactiveOnly = true }
        });

        JsonElement isoRes = await client.CallToolJsonAsync(
            "run_flow",
            new Dictionary<string, object?>
            {
                ["windowRef"] = win.WindowRef,
                ["stepsJson"] = optionalSwitchIsolationJson
            },
            allowToolError: false,
            ct: cts.Token);

        Assert.Equal("Ok", isoRes.GetProperty("status").GetString());
        Assert.Equal(4, isoRes.GetProperty("completedSteps").GetInt32());
        JsonElement step1Res = isoRes.GetProperty("stepResults")[1];
        Assert.Equal("ERR_WINDOW_NOT_FOUND", step1Res.GetProperty("reason").GetString());
        Assert.Contains("前置可选切窗未命中", step1Res.GetProperty("detail").GetString());

        // 4. A-9 回归：即使在 permissive 模式下，launch_app 也严禁启动 powershell.exe / cmd.exe 等脚本解释器
        JsonElement scriptBlocked = await client.CallToolJsonAsync(
            "launch_app",
            new Dictionary<string, object?>
            {
                ["target"] = "powershell.exe",
                ["arguments"] = "-NoProfile -Command Write-Host blocked",
                ["waitForWindow"] = false
            },
            allowToolError: true,
            ct: cts.Token);

        Assert.Equal("Rejected", scriptBlocked.GetProperty("status").GetString());
        Assert.Equal("ERR_NOT_AUTHORIZED", scriptBlocked.GetProperty("reason").GetString());

        output.WriteLine("[V402] wait_ms 后台流水线、密码框硬阻断、A-1 可选切窗隔离与 A-9 脚本宿主拦截全部通过。");
    }

    [Fact]
    [Trait("Category", "V4")]
    [Trait("Category", "RequiresDefaultDesktop")]
    public async Task V403_Interactive_ObserveSom_MarkIdAct_VisualDelta_AndSingleFocusBatch()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var sandbox = new E2ETestSandbox();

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
            "E2E-V403-SomVisual",
            bounds: "120,120,560,420",
            ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-V403-SomVisual", ct: cts.Token);
        await Task.Delay(300, cts.Token);

        // 1. observe(mode="som") 返回带编号 marks + 原生 ImageContentBlock
        JsonElement somJson = await client.CallToolJsonAsync(
            "observe",
            new Dictionary<string, object?>
            {
                ["windowRef"] = win.WindowRef,
                ["mode"] = "som",
                ["maxImageEdge"] = 1280
            },
            allowToolError: false,
            ct: cts.Token);

        Assert.Equal("Ok", somJson.GetProperty("status").GetString());
        Assert.True(somJson.GetProperty("imageAttached").GetBoolean());
        string somFrameId = somJson.GetProperty("frameId").GetString()!;
        JsonElement marks = somJson.GetProperty("marks");
        Assert.True(marks.GetArrayLength() > 0, "SoM 模式应标注出至少 1 个交互控件");

        int? buttonMarkId = null;
        int? editMarkId = null;
        foreach (JsonElement m in marks.EnumerateArray())
        {
            string ctrl = m.GetProperty("controlType").GetString() ?? string.Empty;
            if (!buttonMarkId.HasValue && ctrl.Equals("Button", StringComparison.OrdinalIgnoreCase))
            {
                buttonMarkId = m.GetProperty("markId").GetInt32();
            }
            else if (!editMarkId.HasValue && ctrl.Equals("Edit", StringComparison.OrdinalIgnoreCase))
            {
                editMarkId = m.GetProperty("markId").GetInt32();
            }
        }

        Assert.True(buttonMarkId.HasValue, "SoM marks 中未找到 Button 编号");

        // 2. 用 frameId + markId 执行点击并自动验证视觉增量 + 返回 ROI 结果图
        JsonElement actRes = await client.CallToolJsonAsync(
            "act",
            new Dictionary<string, object?>
            {
                ["windowRef"] = win.WindowRef,
                ["frameId"] = somFrameId,
                ["markId"] = buttonMarkId.Value,
                ["action"] = "Click",
                ["verifyVisualDelta"] = true,
                ["returnAfterImage"] = "roi"
            },
            allowToolError: false,
            ct: cts.Token);

        Assert.Equal("Ok", actRes.GetProperty("envelope").GetProperty("status").GetString());
        Assert.True(actRes.GetProperty("afterImageAttached").GetBoolean());
        Assert.True(actRes.GetProperty("visualDelta").GetProperty("compared").GetBoolean());

        // 3. 在真实活动桌面上验证 4 步直达微批处理仅切前 <= 1 次
        if (editMarkId.HasValue)
        {
            string batchSteps = JsonSerializer.Serialize(new object[]
            {
                new { kind = "act", frameId = somFrameId, markId = editMarkId.Value, action = "SetText", value = "v4-batch-ok", adapter = "direct", textMode = "replace_all" },
                new { kind = "wait_ms", delayMs = 25 },
                new { kind = "act", action = "PressKey", value = "Tab" },
                new { kind = "act", action = "ScrollWheel", wheelDelta = -2, deliveryMode = "foreground" }
            });
            JsonElement batchFlow = await client.CallToolJsonAsync(
                "run_flow",
                new Dictionary<string, object?>
                {
                    ["windowRef"] = win.WindowRef,
                    ["stepsJson"] = batchSteps,
                    ["verifyVisualDelta"] = true,
                    ["returnAfterImage"] = "window"
                },
                allowToolError: false,
                ct: cts.Token);

            Assert.Equal("Ok", batchFlow.GetProperty("status").GetString());
            Assert.Equal(4, batchFlow.GetProperty("completedSteps").GetInt32());
            Assert.InRange(batchFlow.GetProperty("focusSwitchCount").GetInt32(), 0, 1);
            Assert.True(batchFlow.GetProperty("afterImageAttached").GetBoolean());
        }

        output.WriteLine($"[V403] SoM 标注({marks.GetArrayLength()}个) + markId 点击 + 视觉增量 + 单次焦点批处理全部通过。");
    }
}
