using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace PhantomWin.Tests.E2E;

/// <summary>
/// 基于 ModelContextProtocol 2.4.0 StdioClientTransport 的端到端测试客户端，
/// 负责以隔离环境变量拉起 PhantomWin.Host.exe，并强类型解析 7 个 MCP 工具返回结构。
/// </summary>
public sealed class McpStdioTestClient : IAsyncDisposable
{
    private static readonly string[] ExpectedToolNames =
    [
        "list_windows",
        "inspect_window_profile",
        "observe",
        "act",
        "wait_for",
        "operation_status",
        "launch_managed",
        "launch_app",
        "run_flow"
    ];

    private readonly McpClient _client;
    private readonly IReadOnlyDictionary<string, McpClientTool> _tools;
    private readonly ConcurrentQueue<string> _stderrLines;

    private McpStdioTestClient(
        McpClient client,
        IReadOnlyDictionary<string, McpClientTool> tools,
        ConcurrentQueue<string> stderrLines)
    {
        _client = client;
        _tools = tools;
        _stderrLines = stderrLines;
    }

    public IReadOnlyCollection<string> RegisteredToolNames => _tools.Keys.ToArray();

    public IReadOnlyList<string> GetStderrSnapshot() => _stderrLines.ToArray();

    public static async Task<McpStdioTestClient> ConnectAsync(
        E2ETestSandbox sandbox,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sandbox);

        var stderrLines = new ConcurrentQueue<string>();
        var transportOptions = new StdioClientTransportOptions
        {
            Command = sandbox.HostExePath,
            Name = "PhantomWin.E2E",
            Arguments = [],
            EnvironmentVariables = sandbox.BuildHostEnvironmentVariables(),
            WorkingDirectory = Path.GetDirectoryName(sandbox.HostExePath) ?? sandbox.RepoRoot,
            ShutdownTimeout = TimeSpan.FromSeconds(3),
            StandardErrorLines = line =>
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    stderrLines.Enqueue(line);
                }
            }
        };

        var transport = new StdioClientTransport(transportOptions);
        McpClient client = await McpClient.CreateAsync(transport, cancellationToken: ct).ConfigureAwait(false);

        try
        {
            IList<McpClientTool> listedTools = await client.ListToolsAsync(cancellationToken: ct).ConfigureAwait(false);
            var toolMap = new Dictionary<string, McpClientTool>(StringComparer.Ordinal);
            foreach (McpClientTool tool in listedTools)
            {
                toolMap[tool.Name] = tool;
            }

            foreach (string expected in ExpectedToolNames)
            {
                if (!toolMap.ContainsKey(expected))
                {
                    throw new InvalidOperationException(
                        $"MCP Server 缺少预期工具 '{expected}'，实际已注册：[{string.Join(", ", toolMap.Keys)}]");
                }
            }

            return new McpStdioTestClient(client, toolMap, stderrLines);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<McpListWindowsResponse> ListWindowsAsync(
        string? filter = null,
        bool? includeUnauthorized = null,
        CancellationToken ct = default)
    {
        var args = new Dictionary<string, object?>();
        if (filter is not null)
        {
            args["filter"] = filter;
        }

        if (includeUnauthorized.HasValue)
        {
            args["includeUnauthorized"] = includeUnauthorized.Value;
        }

        JsonElement root = await CallJsonToolAsync("list_windows", args, allowToolError: false, ct).ConfigureAwait(false);
        var windows = new List<McpWindowSummary>();

        if (root.TryGetProperty("windows", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in arr.EnumerateArray())
            {
                windows.Add(new McpWindowSummary(
                    WindowRef: ReadRefString(item, "windowRef") ?? string.Empty,
                    ExeName: ReadString(item, "exeName") ?? string.Empty,
                    Title: ReadString(item, "title"),
                    State: ReadEnumName(item, "state", typeof(Contracts.Identity.WindowVisualState)) ?? "Visible",
                    Authorized: ReadBool(item, "authorized"),
                    IsManagedBrowser: ReadBool(item, "isManagedBrowser")));
            }
        }

        return new McpListWindowsResponse(windows, root.Clone());
    }

    public async Task<McpWindowSummary> WaitForWindowAsync(
        string exeName,
        string? titleSubstring = null,
        bool? includeUnauthorized = null,
        int timeoutMs = 8000,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            McpListWindowsResponse list = await ListWindowsAsync(
                filter: titleSubstring ?? exeName,
                includeUnauthorized: includeUnauthorized,
                ct: ct).ConfigureAwait(false);

            McpWindowSummary? found = list.Windows.FirstOrDefault(w =>
                string.Equals(w.ExeName, exeName, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrEmpty(titleSubstring) ||
                 (w.Title is not null && w.Title.Contains(titleSubstring, StringComparison.Ordinal))));

            if (found is not null)
            {
                return found;
            }

            await Task.Delay(50, ct).ConfigureAwait(false);
        }

        throw new TimeoutException($"在 {timeoutMs}ms 内未在 list_windows 中发现窗口 '{exeName}' (title~='{titleSubstring}')");
    }

    public async Task<McpInspectProfileResponse> InspectWindowProfileAsync(
        string windowRef,
        CancellationToken ct = default)
    {
        var args = new Dictionary<string, object?>
        {
            ["windowRef"] = windowRef
        };

        (CallToolResult raw, JsonElement? rootOpt) = await CallRawToolAsync("inspect_window_profile", args, ct).ConfigureAwait(false);
        if (rootOpt is not { ValueKind: JsonValueKind.Object } root)
        {
            return new McpInspectProfileResponse(
                IsError: raw.IsError == true,
                Profile: null,
                RawText: ExtractText(raw),
                RawJson: null);
        }

        if (root.TryGetProperty("exeName", out _))
        {
            var admitted = ReadAdmissionKeys(root, "admittedActions");
            var learnedUnsafe = ReadAdmissionKeys(root, "learnedUnsafe");
            var profile = new McpWindowProfile(
                WindowRef: ReadRefString(root, "windowRef") ?? windowRef,
                ExeName: ReadString(root, "exeName") ?? string.Empty,
                ExePath: ReadString(root, "exePath") ?? string.Empty,
                Title: ReadString(root, "title") ?? string.Empty,
                ClassName: ReadString(root, "className") ?? string.Empty,
                Framework: ReadEnumName(root, "framework", typeof(Contracts.Identity.WindowFramework)) ?? "Unknown",
                State: ReadEnumName(root, "state", typeof(Contracts.Identity.WindowVisualState)) ?? "Visible",
                AuthorizedScope: ReadEnumName(root, "authorizedScope", typeof(Contracts.Identity.AuthorizationScope)) ?? "Denied",
                AllowCapture: ReadBool(root, "allowCapture"),
                AllowUnverified: ReadBool(root, "allowUnverified"),
                CaptureProtected: ReadBool(root, "captureProtected"),
                AdmittedActions: admitted,
                LearnedUnsafe: learnedUnsafe,
                IsManagedBrowser: ReadBool(root, "isManagedBrowser"));

            return new McpInspectProfileResponse(raw.IsError == true, profile, ExtractText(raw), root.Clone());
        }

        return new McpInspectProfileResponse(raw.IsError == true, null, ExtractText(raw), root.Clone());
    }

    public async Task<McpObserveResponse> ObserveAsync(
        string windowRef,
        string? mode = null,
        string? query = null,
        string? elementRef = null,
        string? sinceSnapshotId = null,
        int? maxNodes = null,
        int? maxDepth = null,
        string? region = null,
        CancellationToken ct = default)
    {
        var args = new Dictionary<string, object?>
        {
            ["windowRef"] = windowRef
        };

        if (mode is not null)
        {
            args["mode"] = mode;
        }

        if (query is not null)
        {
            args["query"] = query;
        }

        if (elementRef is not null)
        {
            args["elementRef"] = elementRef;
        }

        if (sinceSnapshotId is not null)
        {
            args["sinceSnapshotId"] = sinceSnapshotId;
        }

        if (maxNodes.HasValue)
        {
            args["maxNodes"] = maxNodes.Value;
        }

        if (maxDepth.HasValue)
        {
            args["maxDepth"] = maxDepth.Value;
        }

        if (region is not null)
        {
            args["region"] = region;
        }

        JsonElement root = await CallJsonToolAsync("observe", args, allowToolError: true, ct).ConfigureAwait(false);
        McpSnapshotSummary? snapshot = null;

        if (root.TryGetProperty("snapshot", out JsonElement snapElem) && snapElem.ValueKind == JsonValueKind.Object)
        {
            var elements = new List<McpObservedElement>();
            if (snapElem.TryGetProperty("elements", out JsonElement els) && els.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement el in els.EnumerateArray())
                {
                    JsonElement fp = el.TryGetProperty("fingerprint", out JsonElement fpElem) ? fpElem : default;
                    var actions = new List<string>();
                    if (el.TryGetProperty("supportedActions", out JsonElement actArr) && actArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement a in actArr.EnumerateArray())
                        {
                            string? actionName = a.ValueKind == JsonValueKind.String
                                ? a.GetString()
                                : a.ValueKind == JsonValueKind.Number && a.TryGetInt32(out int av)
                                    ? Enum.GetName(typeof(Contracts.Operations.ActionKind), av)
                                    : null;
                            if (!string.IsNullOrWhiteSpace(actionName))
                            {
                                actions.Add(actionName);
                            }
                        }
                    }

                    elements.Add(new McpObservedElement(
                        Ref: ReadRefString(el, "ref") ?? string.Empty,
                        ControlType: fp.ValueKind == JsonValueKind.Object ? ReadString(fp, "controlType") ?? string.Empty : string.Empty,
                        AutomationId: fp.ValueKind == JsonValueKind.Object ? ReadString(fp, "automationId") ?? string.Empty : string.Empty,
                        Name: fp.ValueKind == JsonValueKind.Object ? ReadString(fp, "name") ?? string.Empty : string.Empty,
                        IsEnabled: ReadBool(el, "isEnabled"),
                        IsOffscreen: ReadBool(el, "isOffscreen"),
                        IsPassword: ReadBool(el, "isPassword"),
                        SupportedActions: actions,
                        SafeValuePreview: ReadString(el, "safeValuePreview")));
                }
            }

            snapshot = new McpSnapshotSummary(
                SnapshotId: ReadString(snapElem, "snapshotId") ?? string.Empty,
                SnapshotSeq: ReadInt(snapElem, "snapshotSeq"),
                WindowRef: ReadRefString(snapElem, "windowRef") ?? windowRef,
                WindowGeneration: ReadLong(snapElem, "windowGeneration"),
                WorkerEpoch: ReadInt(snapElem, "workerEpoch"),
                Elements: elements,
                Truncated: ReadBool(snapElem, "truncated"),
                TotalVisited: ReadInt(snapElem, "totalVisited"));
        }

        McpUntrustedVisionSummary? untrusted = null;
        if (TryGetPropertyIgnoreCase(root, "untrusted", out JsonElement untrustedElem) &&
            untrustedElem.ValueKind == JsonValueKind.Object)
        {
            var lines = new List<McpOcrLineSummary>();
            if (TryGetPropertyIgnoreCase(untrustedElem, "lines", out JsonElement linesArr) &&
                linesArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement lineEl in linesArr.EnumerateArray())
                {
                    if (lineEl.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    (int left, int top) = ReadPoint(lineEl, "topLeft");
                    (int right, int bottom) = ReadPoint(lineEl, "bottomRight");
                    lines.Add(new McpOcrLineSummary(
                        Text: ReadString(lineEl, "text") ?? string.Empty,
                        RawText: ReadString(lineEl, "rawText") ?? string.Empty,
                        Left: left,
                        Top: top,
                        Right: right,
                        Bottom: bottom,
                        WasUpscaled2x: ReadBool(lineEl, "wasUpscaled2x")));
                }
            }

            var targets = new List<McpOcrTargetSummary>();
            if (TryGetPropertyIgnoreCase(untrustedElem, "targets", out JsonElement targetsArr) &&
                targetsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement targetEl in targetsArr.EnumerateArray())
                {
                    if (targetEl.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    JsonElement boundsEl = TryGetPropertyIgnoreCase(targetEl, "screenBounds", out JsonElement b) ? b : default;
                    (int cx, int cy) = ReadPoint(targetEl, "screenCenter");

                    string? boundRef = null;
                    string? boundControlType = null;
                    string? boundName = null;
                    var boundActions = new List<string>();
                    if (TryGetPropertyIgnoreCase(targetEl, "target", out JsonElement uiaEl) &&
                        uiaEl.ValueKind == JsonValueKind.Object)
                    {
                        boundRef = ReadRefString(uiaEl, "ref");
                        if (TryGetPropertyIgnoreCase(uiaEl, "fingerprint", out JsonElement fpEl) &&
                            fpEl.ValueKind == JsonValueKind.Object)
                        {
                            boundControlType = ReadString(fpEl, "controlType");
                            boundName = ReadString(fpEl, "name");
                        }

                        if (TryGetPropertyIgnoreCase(uiaEl, "supportedActions", out JsonElement actArr) &&
                            actArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement actEl in actArr.EnumerateArray())
                            {
                                string? actName = actEl.ValueKind == JsonValueKind.String
                                    ? actEl.GetString()
                                    : actEl.ValueKind == JsonValueKind.Number && actEl.TryGetInt32(out int av)
                                        ? Enum.GetName(typeof(Contracts.Operations.ActionKind), av)
                                        : null;
                                if (!string.IsNullOrWhiteSpace(actName))
                                {
                                    boundActions.Add(actName);
                                }
                            }
                        }
                    }

                    targets.Add(new McpOcrTargetSummary(
                        IsActionable: ReadBool(targetEl, "isActionable"),
                        ErrorCode: ReadEnumName(targetEl, "errorCode", typeof(Contracts.Errors.ErrorCode)) ?? string.Empty,
                        RejectionReason: ReadString(targetEl, "rejectionReason") ?? string.Empty,
                        DiagnosticMessage: ReadString(targetEl, "diagnosticMessage"),
                        Text: ReadString(targetEl, "text") ?? string.Empty,
                        ScreenLeft: boundsEl.ValueKind == JsonValueKind.Object ? ReadInt(boundsEl, "left") : 0,
                        ScreenTop: boundsEl.ValueKind == JsonValueKind.Object ? ReadInt(boundsEl, "top") : 0,
                        ScreenRight: boundsEl.ValueKind == JsonValueKind.Object ? ReadInt(boundsEl, "right") : 0,
                        ScreenBottom: boundsEl.ValueKind == JsonValueKind.Object ? ReadInt(boundsEl, "bottom") : 0,
                        ScreenCenterX: cx,
                        ScreenCenterY: cy,
                        ElementRef: boundRef,
                        ControlType: boundControlType,
                        Name: boundName,
                        SupportedActions: boundActions));
                }
            }

            untrusted = new McpUntrustedVisionSummary(
                Note: ReadString(untrustedElem, "note"),
                SnapshotId: ReadString(untrustedElem, "snapshotId"),
                LanguageTag: ReadString(untrustedElem, "languageTag"),
                FullText: ReadString(untrustedElem, "fullText"),
                UsedTiling: TryGetPropertyIgnoreCase(untrustedElem, "usedTiling", out JsonElement ut) && ut.ValueKind is JsonValueKind.True or JsonValueKind.False ? ut.GetBoolean() : null,
                TileCount: TryGetPropertyIgnoreCase(untrustedElem, "tileCount", out JsonElement tc) && tc.TryGetInt32(out int tcv) ? tcv : null,
                UsedSmallTextUpscale: TryGetPropertyIgnoreCase(untrustedElem, "usedSmallTextUpscale", out JsonElement ust) && ust.ValueKind is JsonValueKind.True or JsonValueKind.False ? ust.GetBoolean() : null,
                UpscaledRegionCount: TryGetPropertyIgnoreCase(untrustedElem, "upscaledRegionCount", out JsonElement urc) && urc.TryGetInt32(out int urcv) ? urcv : null,
                Lines: lines,
                Targets: targets);
        }

        return new McpObserveResponse(
            Status: ReadEnumName(root, "status", typeof(Contracts.Operations.OperationStatus)) ?? string.Empty,
            Reason: ReadEnumName(root, "reason", typeof(Contracts.Errors.ErrorCode)) ?? string.Empty,
            OperationId: ReadString(root, "operationId") ?? string.Empty,
            WindowRef: ReadRefString(root, "windowRef"),
            Mode: ReadString(root, "mode") ?? "tree",
            UntrustedBanner: ReadString(root, "untrustedBanner"),
            Snapshot: snapshot,
            RawJson: root.Clone(),
            Detail: ReadString(root, "detail"),
            FrameId: ReadString(root, "frameId"),
            Border: ReadEnumName(root, "border", typeof(Contracts.Operations.BorderStatus)),
            FrameTrust: ReadEnumName(root, "frameTrust", typeof(Contracts.Operations.FrameTrust)),
            FrameHash: ReadString(root, "frameHash"),
            ImageBase64Png: ReadString(root, "imageBase64Png"),
            Untrusted: untrusted);
    }

    private static (int X, int Y) ReadPoint(JsonElement parent, string propName)
    {
        if (TryGetPropertyIgnoreCase(parent, propName, out JsonElement pt) && pt.ValueKind == JsonValueKind.Object)
        {
            return (ReadInt(pt, "x"), ReadInt(pt, "y"));
        }

        return (0, 0);
    }

    public async Task<McpActResponse> ActAsync(
        string windowRef,
        string? elementRef,
        string action,
        string? value = null,
        bool? toggleState = null,
        double? scrollHorizontalPercent = null,
        double? scrollVerticalPercent = null,
        string? expect = null,
        string? confirmToken = null,
        int? timeoutMs = null,
        string? idempotencyKey = null,
        string? frameId = null,
        double? frameX = null,
        double? frameY = null,
        string? adapter = null,
        string? textMode = null,
        string? cssSelector = null,
        string? targetUrl = null,
        CancellationToken ct = default)
    {
        var args = new Dictionary<string, object?>
        {
            ["windowRef"] = windowRef,
            ["action"] = action
        };

        if (elementRef is not null)
        {
            args["elementRef"] = elementRef;
        }

        if (value is not null)
        {
            args["value"] = value;
        }

        if (toggleState.HasValue)
        {
            args["toggleState"] = toggleState.Value;
        }

        if (scrollHorizontalPercent.HasValue)
        {
            args["scrollHorizontalPercent"] = scrollHorizontalPercent.Value;
        }

        if (scrollVerticalPercent.HasValue)
        {
            args["scrollVerticalPercent"] = scrollVerticalPercent.Value;
        }

        if (expect is not null)
        {
            args["expect"] = expect;
        }

        if (confirmToken is not null)
        {
            args["confirmToken"] = confirmToken;
        }

        if (timeoutMs.HasValue)
        {
            args["timeoutMs"] = timeoutMs.Value;
        }

        if (idempotencyKey is not null)
        {
            args["idempotencyKey"] = idempotencyKey;
        }

        if (frameId is not null)
        {
            args["frameId"] = frameId;
        }

        if (frameX.HasValue)
        {
            args["frameX"] = frameX.Value;
        }

        if (frameY.HasValue)
        {
            args["frameY"] = frameY.Value;
        }

        if (adapter is not null)
        {
            args["adapter"] = adapter;
        }

        if (textMode is not null)
        {
            args["textMode"] = textMode;
        }

        if (cssSelector is not null)
        {
            args["cssSelector"] = cssSelector;
        }

        if (targetUrl is not null)
        {
            args["targetUrl"] = targetUrl;
        }

        JsonElement root = await CallJsonToolAsync("act", args, allowToolError: true, ct).ConfigureAwait(false);
        McpOperationEnvelope envelope = root.TryGetProperty("envelope", out JsonElement envElem) && envElem.ValueKind == JsonValueKind.Object
            ? ParseEnvelope(envElem)
            : ParseEnvelope(root);

        List<McpGuardEventSummary> guardEvents = [];
        if (root.TryGetProperty("guardEvents", out JsonElement geArr) && geArr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement ge in geArr.EnumerateArray())
            {
                guardEvents.Add(ParseGuardEvent(ge));
            }
        }

        return new McpActResponse(
            Envelope: envelope,
            Dispatched: ReadBool(root, "dispatched"),
            Confirmed: ReadBool(root, "confirmed"),
            Tier: ReadString(root, "tier"),
            Guard: ReadEnumName(root, "guard", typeof(Contracts.Operations.GuardVerdict)) ?? string.Empty,
            Postcondition: ReadString(root, "postcondition"),
            ConfirmToken: ReadString(root, "confirmToken"),
            GuardEvents: guardEvents,
            RawJson: root.Clone());
    }

    public async Task<McpLaunchManagedResponse> LaunchManagedAsync(
        string mode = "launch",
        string? initialUrl = null,
        string[]? allowedOrigins = null,
        string[]? allowedHostPatterns = null,
        bool? requireSameOriginAsInitial = null,
        string? executablePath = null,
        bool? preferPipe = null,
        bool? fallbackToLoopbackPort = null,
        bool? headless = null,
        int? timeoutMs = null,
        string? sessionId = null,
        CancellationToken ct = default)
    {
        var args = new Dictionary<string, object?>
        {
            ["mode"] = mode
        };

        if (initialUrl is not null)
        {
            args["initialUrl"] = initialUrl;
        }

        if (allowedOrigins is not null)
        {
            args["allowedOrigins"] = allowedOrigins;
        }

        if (allowedHostPatterns is not null)
        {
            args["allowedHostPatterns"] = allowedHostPatterns;
        }

        if (requireSameOriginAsInitial.HasValue)
        {
            args["requireSameOriginAsInitial"] = requireSameOriginAsInitial.Value;
        }

        if (executablePath is not null)
        {
            args["executablePath"] = executablePath;
        }

        if (preferPipe.HasValue)
        {
            args["preferPipe"] = preferPipe.Value;
        }

        if (fallbackToLoopbackPort.HasValue)
        {
            args["fallbackToLoopbackPort"] = fallbackToLoopbackPort.Value;
        }

        if (headless.HasValue)
        {
            args["headless"] = headless.Value;
        }

        if (timeoutMs.HasValue)
        {
            args["timeoutMs"] = timeoutMs.Value;
        }

        if (sessionId is not null)
        {
            args["sessionId"] = sessionId;
        }

        JsonElement root = await CallJsonToolAsync("launch_managed", args, allowToolError: true, ct).ConfigureAwait(false);
        List<McpManagedSessionSummary> sessions = [];
        if (root.TryGetProperty("sessions", out JsonElement sessArr) && sessArr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement s in sessArr.EnumerateArray())
            {
                sessions.Add(new McpManagedSessionSummary(
                    SessionId: ReadString(s, "sessionId") ?? string.Empty,
                    WindowRef: ReadString(s, "windowRef"),
                    ExeName: ReadString(s, "exeName") ?? string.Empty,
                    TransportMode: ReadString(s, "transportMode") ?? string.Empty,
                    LoopbackPort: TryGetPropertyIgnoreCase(s, "loopbackPort", out JsonElement lpEl) && lpEl.ValueKind == JsonValueKind.Number && lpEl.TryGetInt32(out int lp) ? lp : null,
                    InitialUrl: ReadString(s, "initialUrl")));
            }
        }

        return new McpLaunchManagedResponse(
            Status: ReadEnumName(root, "status", typeof(Contracts.Operations.OperationStatus)) ?? string.Empty,
            Reason: ReadEnumName(root, "reason", typeof(Contracts.Errors.ErrorCode)) ?? string.Empty,
            OperationId: ReadString(root, "operationId") ?? string.Empty,
            Mode: ReadString(root, "mode") ?? string.Empty,
            Dispatched: ReadBool(root, "dispatched"),
            MayAffectForeground: ReadBool(root, "mayAffectForeground"),
            CountsAgainstZeroIntrusion: ReadBool(root, "countsAgainstZeroIntrusion"),
            SessionId: ReadString(root, "sessionId"),
            WindowRef: ReadString(root, "windowRef"),
            ExeName: ReadString(root, "exeName"),
            TransportMode: ReadString(root, "transportMode"),
            LoopbackPort: TryGetPropertyIgnoreCase(root, "loopbackPort", out JsonElement topLpEl) && topLpEl.ValueKind == JsonValueKind.Number && topLpEl.TryGetInt32(out int topLp) ? topLp : null,
            Sessions: sessions,
            Detail: ReadString(root, "detail"),
            RawJson: root.Clone());
    }

    public async Task<McpWaitForResponse> WaitForAsync(
        string windowRef,
        string condition,
        string? queryOrProperty = null,
        string? expectedValue = null,
        int? timeoutMs = null,
        CancellationToken ct = default)
    {
        var args = new Dictionary<string, object?>
        {
            ["windowRef"] = windowRef,
            ["condition"] = condition
        };

        if (queryOrProperty is not null)
        {
            args["queryOrProperty"] = queryOrProperty;
        }

        if (expectedValue is not null)
        {
            args["expectedValue"] = expectedValue;
        }

        if (timeoutMs.HasValue)
        {
            args["timeoutMs"] = timeoutMs.Value;
        }

        JsonElement root = await CallJsonToolAsync("wait_for", args, allowToolError: true, ct).ConfigureAwait(false);
        McpWaitForResultBody? body = null;
        if (root.TryGetProperty("result", out JsonElement resElem) && resElem.ValueKind == JsonValueKind.Object)
        {
            body = new McpWaitForResultBody(
                Matched: ReadBool(resElem, "matched"),
                ElapsedMs: ReadDouble(resElem, "elapsedMs"),
                SnapshotId: ReadString(resElem, "snapshotId"),
                Detail: ReadString(resElem, "detail"));
        }

        return new McpWaitForResponse(
            Status: ReadEnumName(root, "status", typeof(Contracts.Operations.OperationStatus)) ?? string.Empty,
            Reason: ReadEnumName(root, "reason", typeof(Contracts.Errors.ErrorCode)) ?? string.Empty,
            OperationId: ReadString(root, "operationId") ?? string.Empty,
            WindowRef: ReadRefString(root, "windowRef"),
            Result: body,
            RawJson: root.Clone());
    }

    public async Task<McpOperationStatusResponse> OperationStatusAsync(
        string operationId,
        CancellationToken ct = default)
    {
        var args = new Dictionary<string, object?>
        {
            ["operationId"] = operationId
        };

        JsonElement root = await CallJsonToolAsync("operation_status", args, allowToolError: true, ct).ConfigureAwait(false);
        McpOperationEnvelope? envelope = root.TryGetProperty("envelope", out JsonElement envElem) && envElem.ValueKind == JsonValueKind.Object
            ? ParseEnvelope(envElem)
            : null;

        List<McpGuardEventSummary> lateEvents = [];
        if (root.TryGetProperty("lateGuardEvents", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in arr.EnumerateArray())
            {
                lateEvents.Add(ParseGuardEvent(item));
            }
        }

        return new McpOperationStatusResponse(
            OperationId: ReadString(root, "operationId") ?? operationId,
            State: ReadEnumName(root, "state", typeof(Contracts.Operations.LedgerState)) ?? string.Empty,
            Envelope: envelope,
            Dispatched: ReadBool(root, "dispatched"),
            Confirmed: ReadBool(root, "confirmed"),
            LateGuardEvents: lateEvents,
            GlobalFrozen: ReadBool(root, "globalFrozen"),
            RawJson: root.Clone());
    }

    public ValueTask DisposeAsync() => _client.DisposeAsync();

    public Task<JsonElement> CallToolJsonAsync(
        string toolName,
        IReadOnlyDictionary<string, object?> arguments,
        bool allowToolError = true,
        CancellationToken ct = default) =>
        CallJsonToolAsync(toolName, arguments, allowToolError, ct);

    private async Task<JsonElement> CallJsonToolAsync(
        string toolName,
        IReadOnlyDictionary<string, object?> arguments,
        bool allowToolError,
        CancellationToken ct)
    {
        (CallToolResult result, JsonElement? parsed) = await CallRawToolAsync(toolName, arguments, ct).ConfigureAwait(false);
        if (!allowToolError && result.IsError == true)
        {
            throw new InvalidOperationException(
                $"工具 '{toolName}' 返回 IsError=true：{ExtractText(result)}");
        }

        if (parsed is { } elem)
        {
            return elem;
        }

        throw new InvalidOperationException(
            $"工具 '{toolName}' 未返回可解析的 JSON 内容：{ExtractText(result)}\nServer stderr:\n{string.Join('\n', _stderrLines.TakeLast(40))}");
    }

    private async Task<(CallToolResult Result, JsonElement? Json)> CallRawToolAsync(
        string toolName,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken ct)
    {
        if (!_tools.TryGetValue(toolName, out McpClientTool? tool))
        {
            throw new InvalidOperationException($"未找到 MCP 工具：{toolName}");
        }

        CallToolResult result = await tool.CallAsync(arguments, cancellationToken: ct).ConfigureAwait(false);
        if (result.StructuredContent is JsonElement structured &&
            structured.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
        {
            return (result, structured.Clone());
        }

        string? text = ExtractText(result);
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(text);
                return (result, doc.RootElement.Clone());
            }
            catch (JsonException)
            {
            }
        }

        return (result, null);
    }

    private static string? ExtractText(CallToolResult result)
    {
        TextContentBlock? block = result.Content?.OfType<TextContentBlock>().FirstOrDefault();
        return block?.Text;
    }

    private static McpOperationEnvelope ParseEnvelope(JsonElement env) => new(
        Status: ReadEnumName(env, "status", typeof(Contracts.Operations.OperationStatus)) ?? string.Empty,
        Reason: ReadEnumName(env, "reason", typeof(Contracts.Errors.ErrorCode)) ?? string.Empty,
        OperationId: ReadString(env, "operationId") ?? string.Empty,
        WindowRef: ReadRefString(env, "windowRef"),
        Generation: ReadLong(env, "generation"),
        WorkerEpoch: ReadInt(env, "workerEpoch"));

    private static McpGuardEventSummary ParseGuardEvent(JsonElement ge) => new(
        Sequence: ReadLong(ge, "sequence"),
        Kind: ReadEnumName(ge, "kind", typeof(Contracts.Operations.GuardEventKind)) ?? string.Empty,
        Pid: ReadInt(ge, "pid"),
        Hwnd: ReadLong(ge, "hwnd"),
        ProcessName: ReadString(ge, "processName"),
        Detail: ReadString(ge, "detail"));

    private static List<McpAdmissionKey> ReadAdmissionKeys(JsonElement parent, string propName)
    {
        var list = new List<McpAdmissionKey>();
        if (!parent.TryGetProperty(propName, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            list.Add(new McpAdmissionKey(
                Framework: ReadEnumName(item, "framework", typeof(Contracts.Identity.WindowFramework)) ?? string.Empty,
                ControlType: ReadString(item, "controlType") ?? string.Empty,
                Action: ReadEnumName(item, "action", typeof(Contracts.Operations.ActionKind)) ?? string.Empty,
                WindowState: ReadEnumName(item, "windowState", typeof(Contracts.Identity.WindowVisualState)) ?? string.Empty,
                ExeName: ReadString(item, "exeName"),
                ExeVersion: ReadString(item, "exeVersion")));
        }

        return list;
    }

    private static string? ReadRefString(JsonElement parent, string propName)
    {
        if (!TryGetPropertyIgnoreCase(parent, propName, out JsonElement val))
        {
            return null;
        }

        if (val.ValueKind == JsonValueKind.String)
        {
            return val.GetString();
        }

        if (val.ValueKind == JsonValueKind.Object)
        {
            if (TryGetPropertyIgnoreCase(val, "value", out JsonElement innerVal) &&
                innerVal.ValueKind == JsonValueKind.String)
            {
                return innerVal.GetString();
            }

            if (TryGetPropertyIgnoreCase(val, "snapshotSeq", out JsonElement seqEl) &&
                TryGetPropertyIgnoreCase(val, "index", out JsonElement idxEl) &&
                seqEl.TryGetInt32(out int seq) &&
                idxEl.TryGetInt32(out int idx))
            {
                return $"s{seq}:e{idx}";
            }
        }

        return null;
    }

    private static string? ReadEnumName(JsonElement parent, string propName, Type enumType)
    {
        if (!TryGetPropertyIgnoreCase(parent, propName, out JsonElement val))
        {
            return null;
        }

        if (val.ValueKind == JsonValueKind.String)
        {
            return val.GetString();
        }

        if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out int num))
        {
            return Enum.GetName(enumType, num) ?? num.ToString();
        }

        return null;
    }

    private static string? ReadString(JsonElement parent, string propName)
    {
        if (!TryGetPropertyIgnoreCase(parent, propName, out JsonElement val))
        {
            return null;
        }

        return val.ValueKind == JsonValueKind.String ? val.GetString() : null;
    }

    private static bool ReadBool(JsonElement parent, string propName)
    {
        if (!TryGetPropertyIgnoreCase(parent, propName, out JsonElement val))
        {
            return false;
        }

        return val.ValueKind == JsonValueKind.True;
    }

    private static int ReadInt(JsonElement parent, string propName)
    {
        if (!TryGetPropertyIgnoreCase(parent, propName, out JsonElement val) ||
            val.ValueKind != JsonValueKind.Number)
        {
            return 0;
        }

        return val.TryGetInt32(out int parsed) ? parsed : 0;
    }

    private static long ReadLong(JsonElement parent, string propName)
    {
        if (!TryGetPropertyIgnoreCase(parent, propName, out JsonElement val) ||
            val.ValueKind != JsonValueKind.Number)
        {
            return 0;
        }

        return val.TryGetInt64(out long parsed) ? parsed : 0;
    }

    private static double ReadDouble(JsonElement parent, string propName)
    {
        if (!TryGetPropertyIgnoreCase(parent, propName, out JsonElement val) ||
            val.ValueKind != JsonValueKind.Number)
        {
            return 0;
        }

        return val.TryGetDouble(out double parsed) ? parsed : 0;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string propName, out JsonElement value)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            value = default;
            return false;
        }

        if (obj.TryGetProperty(propName, out value))
        {
            return true;
        }

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }
}

public sealed record McpWindowSummary(
    string WindowRef,
    string ExeName,
    string? Title,
    string State,
    bool Authorized,
    bool IsManagedBrowser = false);

public sealed record McpListWindowsResponse(
    IReadOnlyList<McpWindowSummary> Windows,
    JsonElement RawJson);

public sealed record McpAdmissionKey(
    string Framework,
    string ControlType,
    string Action,
    string WindowState,
    string? ExeName,
    string? ExeVersion);

public sealed record McpWindowProfile(
    string WindowRef,
    string ExeName,
    string ExePath,
    string Title,
    string ClassName,
    string Framework,
    string State,
    string AuthorizedScope,
    bool AllowCapture,
    bool AllowUnverified,
    bool CaptureProtected,
    IReadOnlyList<McpAdmissionKey> AdmittedActions,
    IReadOnlyList<McpAdmissionKey> LearnedUnsafe,
    bool IsManagedBrowser = false);

public sealed record McpInspectProfileResponse(
    bool IsError,
    McpWindowProfile? Profile,
    string? RawText,
    JsonElement? RawJson);

public sealed record McpObservedElement(
    string Ref,
    string ControlType,
    string AutomationId,
    string Name,
    bool IsEnabled,
    bool IsOffscreen,
    bool IsPassword,
    IReadOnlyList<string> SupportedActions,
    string? SafeValuePreview);

public sealed record McpSnapshotSummary(
    string SnapshotId,
    int SnapshotSeq,
    string WindowRef,
    long WindowGeneration,
    int WorkerEpoch,
    IReadOnlyList<McpObservedElement> Elements,
    bool Truncated,
    int TotalVisited)
{
    public McpObservedElement RequireByName(string name, string? controlType = null) =>
        Elements.FirstOrDefault(e =>
            string.Equals(e.Name, name, StringComparison.Ordinal) &&
            (controlType is null || string.Equals(e.ControlType, controlType, StringComparison.OrdinalIgnoreCase)))
        ?? throw new InvalidOperationException(
            $"快照 {SnapshotId} 中未找到元素 Name='{name}', ControlType='{controlType ?? "*"}'（现有元素数：{Elements.Count}）。");

    public McpObservedElement RequireEditableInput() =>
        Elements.FirstOrDefault(e =>
            string.Equals(e.ControlType, "Edit", StringComparison.OrdinalIgnoreCase) &&
            !e.IsPassword)
        ?? throw new InvalidOperationException($"快照 {SnapshotId} 中未找到非密码 Edit 控件。");

    public McpObservedElement RequirePasswordInput() =>
        Elements.FirstOrDefault(e => e.IsPassword)
        ?? throw new InvalidOperationException($"快照 {SnapshotId} 中未找到密码框控件。");
}

public sealed record McpOcrLineSummary(
    string Text,
    string RawText,
    int Left,
    int Top,
    int Right,
    int Bottom,
    bool WasUpscaled2x);

public sealed record McpOcrTargetSummary(
    bool IsActionable,
    string ErrorCode,
    string RejectionReason,
    string? DiagnosticMessage,
    string Text,
    int ScreenLeft,
    int ScreenTop,
    int ScreenRight,
    int ScreenBottom,
    int ScreenCenterX,
    int ScreenCenterY,
    string? ElementRef,
    string? ControlType,
    string? Name,
    IReadOnlyList<string> SupportedActions);

public sealed record McpUntrustedVisionSummary(
    string? Note,
    string? SnapshotId,
    string? LanguageTag,
    string? FullText,
    bool? UsedTiling,
    int? TileCount,
    bool? UsedSmallTextUpscale,
    int? UpscaledRegionCount,
    IReadOnlyList<McpOcrLineSummary> Lines,
    IReadOnlyList<McpOcrTargetSummary> Targets);

public sealed record McpObserveResponse(
    string Status,
    string Reason,
    string OperationId,
    string? WindowRef,
    string Mode,
    string? UntrustedBanner,
    McpSnapshotSummary? Snapshot,
    JsonElement RawJson,
    string? Detail = null,
    string? FrameId = null,
    string? Border = null,
    string? FrameTrust = null,
    string? FrameHash = null,
    string? ImageBase64Png = null,
    McpUntrustedVisionSummary? Untrusted = null);

public sealed record McpOperationEnvelope(
    string Status,
    string Reason,
    string OperationId,
    string? WindowRef,
    long Generation,
    int WorkerEpoch);

public sealed record McpGuardEventSummary(
    long Sequence,
    string Kind,
    int Pid,
    long Hwnd,
    string? ProcessName,
    string? Detail);

public sealed record McpActResponse(
    McpOperationEnvelope Envelope,
    bool Dispatched,
    bool Confirmed,
    string? Tier,
    string Guard,
    string? Postcondition,
    string? ConfirmToken,
    IReadOnlyList<McpGuardEventSummary> GuardEvents,
    JsonElement RawJson);

public sealed record McpWaitForResultBody(
    bool Matched,
    double ElapsedMs,
    string? SnapshotId,
    string? Detail);

public sealed record McpWaitForResponse(
    string Status,
    string Reason,
    string OperationId,
    string? WindowRef,
    McpWaitForResultBody? Result,
    JsonElement RawJson);

public sealed record McpOperationStatusResponse(
    string OperationId,
    string State,
    McpOperationEnvelope? Envelope,
    bool Dispatched,
    bool Confirmed,
    IReadOnlyList<McpGuardEventSummary> LateGuardEvents,
    bool GlobalFrozen,
    JsonElement RawJson);

public sealed record McpManagedSessionSummary(
    string SessionId,
    string? WindowRef,
    string ExeName,
    string TransportMode,
    int? LoopbackPort,
    string? InitialUrl);

public sealed record McpLaunchManagedResponse(
    string Status,
    string Reason,
    string OperationId,
    string Mode,
    bool Dispatched,
    bool MayAffectForeground,
    bool CountsAgainstZeroIntrusion,
    string? SessionId,
    string? WindowRef,
    string? ExeName,
    string? TransportMode,
    int? LoopbackPort,
    IReadOnlyList<McpManagedSessionSummary> Sessions,
    string? Detail,
    JsonElement RawJson);
