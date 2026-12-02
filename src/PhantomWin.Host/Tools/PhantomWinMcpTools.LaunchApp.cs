using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;
using PhantomWin.Policy;

namespace PhantomWin.Host.Tools;

public sealed partial class PhantomWinMcpTools
{
    [McpServerTool(Name = "launch_app", Destructive = true, UseStructuredContent = true)]
    [Description("在本机真实桌面直接启动桌面应用或打开文档（支持常用别名如 wps excel/wps/notepad、exe 名称、完整路径或 .lnk 快捷方式），可选等待窗口就绪并返回 windowRef。")]
    public async Task<CallToolResult> LaunchAppAsync(
        [Description("目标应用名、别名（如 wps excel / wps / excel / notepad）、可执行文件或文档路径。")] string target,
        [Description("可选命令行参数（例如文件路径或启动开关）。")] string? arguments = null,
        [Description("可选工作目录。")] string? workingDirectory = null,
        [Description("是否等待目标应用窗口出现并返回 windowRef（默认 true）。")] bool waitForWindow = true,
        [Description("用于匹配目标窗口标题或进程名的可选子串过滤。")] string? windowFilter = null,
        [Description("若目标应用窗口已存在是否直接复用而不重复启动（默认 false）。")] bool reuseExisting = false,
        [Description("等待窗口出现的超时毫秒数（默认 15000，上限 60000）。")] int timeoutMs = 15000,
        CancellationToken ct = default)
    {
        (CallToolResult toolResult, _) = await ExecuteLaunchAppCoreAsync(
            target,
            arguments,
            workingDirectory,
            waitForWindow,
            windowFilter,
            reuseExisting,
            timeoutMs,
            ct).ConfigureAwait(false);
        return toolResult;
    }

    internal async Task<(CallToolResult ToolResult, LaunchAppToolResponse Dto)> ExecuteLaunchAppCoreAsync(
        string target,
        string? arguments = null,
        string? workingDirectory = null,
        bool waitForWindow = true,
        string? windowFilter = null,
        bool reuseExisting = false,
        int timeoutMs = 15000,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        using IDisposable policyBatch = _policy.BeginEvaluationBatch();
        string opId = NextOperationId("launch_app");

        if (string.IsNullOrWhiteSpace(target))
        {
            sw.Stop();
            return BuildLaunchAppFailure(opId, OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT,
                sw.Elapsed.TotalMilliseconds, "target 不能为空。");
        }

        ResolvedLaunchTarget resolved = ShortcutAndLaunchTargetResolver.ResolveAppLaunchTarget(target.Trim(), arguments);
        if (string.IsNullOrWhiteSpace(resolved.FilePath))
        {
            sw.Stop();
            return BuildLaunchAppFailure(opId, OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT,
                sw.Elapsed.TotalMilliseconds, $"未能解析目标应用或文件 '{target.Trim()}'，请提供完整可执行文件路径。");
        }

        string resolvedExeName = Path.GetFileName(resolved.FilePath);
        string? underlyingTargetPath = resolved.UnderlyingTargetPath;
        string? underlyingExeName = string.IsNullOrWhiteSpace(underlyingTargetPath)
            ? null
            : Path.GetFileName(underlyingTargetPath);

        // A-9：同时校验快捷方式/协议外壳与其解析出的底层真实目标，禁止经 .lnk/.url 绕过硬黑名单或静默执行脚本宿主
        if (ShortcutAndLaunchTargetResolver.IsDeniedOrDangerousLaunchTarget(resolved.FilePath, resolvedExeName, resolved.EffectiveArguments, out string denyReason) ||
            (!string.IsNullOrWhiteSpace(underlyingTargetPath) &&
             ShortcutAndLaunchTargetResolver.IsDeniedOrDangerousLaunchTarget(underlyingTargetPath, underlyingExeName ?? string.Empty, resolved.EffectiveArguments, out denyReason)))
        {
            sw.Stop();
            return BuildLaunchAppFailure(opId, OperationStatus.Rejected, ErrorCode.ERR_NOT_AUTHORIZED,
                sw.Elapsed.TotalMilliseconds, denyReason);
        }

        if (!_policy.IsPermissiveMode)
        {
            string policyPath = !string.IsNullOrWhiteSpace(underlyingTargetPath) ? underlyingTargetPath : resolved.FilePath;
            string policyExe = !string.IsNullOrWhiteSpace(underlyingExeName) ? underlyingExeName : resolvedExeName;
            AuthorizationScope scope = _policy.GetScopeWithExtendedDetails(
                policyPath,
                policyExe,
                out _,
                out _,
                out _,
                out _,
                out _);
            if (scope != AuthorizationScope.ReadWrite)
            {
                sw.Stop();
                return BuildLaunchAppFailure(opId, OperationStatus.Rejected, ErrorCode.ERR_NOT_AUTHORIZED,
                    sw.Elapsed.TotalMilliseconds, $"严格模式下进程 '{policyExe}' 未获 ReadWrite 策略授权。");
            }
        }

        if (reuseExisting)
        {
            WindowSummary? existing = FindMatchingWindowForLaunch(
                _registry.ListWindows(null, includeUnauthorized: false, _policy, includeProfile: true, _admissions),
                existingWindowRefs: null,
                launchedPid: 0,
                launchedStartTicks: 0,
                resolved.ExpectedExeNames,
                windowFilter);
            if (existing is not null)
            {
                sw.Stop();
                var reusedDto = new LaunchAppToolResponse(
                    Status: OperationStatus.Ok,
                    Reason: ErrorCode.None,
                    OperationId: opId,
                    WindowRef: existing.WindowRef,
                    Window: existing,
                    Pid: null,
                    LaunchedPath: resolved.FilePath,
                    ReusedExisting: true,
                    ElapsedMs: sw.Elapsed.TotalMilliseconds,
                    Detail: $"已复用现有窗口 {existing.WindowRef} ({existing.ExeName})。");
                _auditLogger.Log("launch_app", opId, existing.WindowRef.Value, "launch_app", null, null, false,
                    nameof(OperationStatus.Ok), nameof(ErrorCode.None), sw.Elapsed.TotalMilliseconds, "reused_existing");
                return (CompactFormatter.ToToolResult(reusedDto), reusedDto);
            }
        }

        IReadOnlyList<WindowSummary> baselineWindows = _registry.ListWindows(
            null, includeUnauthorized: false, _policy, includeProfile: false);
        var baselineRefs = new HashSet<string>(baselineWindows.Select(w => w.WindowRef.Value), StringComparer.Ordinal);

        Process? launchedProc;
        try
        {
            // 严禁子进程继承 MCP 宿主的 stdio 管道（Electron/Chromium 应用会向 stdout 写日志导致 JSON-RPC 断流），
            // 因此统一通过 ShellExecute 独立拉起桌面应用。
            var psi = new ProcessStartInfo
            {
                FileName = resolved.FilePath,
                Arguments = resolved.EffectiveArguments ?? string.Empty,
                UseShellExecute = true
            };

            if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory.Trim()))
            {
                psi.WorkingDirectory = workingDirectory.Trim();
            }
            else if (File.Exists(resolved.FilePath))
            {
                string? dir = Path.GetDirectoryName(resolved.FilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    psi.WorkingDirectory = dir;
                }
            }

            launchedProc = Process.Start(psi);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return BuildLaunchAppFailure(opId, OperationStatus.Failed, ErrorCode.ERR_INTERNAL,
                sw.Elapsed.TotalMilliseconds, $"启动 '{resolved.FilePath}' 失败: {ex.Message}");
        }

        int launchedPid = 0;
        long launchedStartTicks = 0;
        if (launchedProc is not null)
        {
            try
            {
                launchedPid = launchedProc.Id;
                launchedStartTicks = WindowIdentityResolver.GetProcessStartTimeUtcTicks(launchedPid);
            }
            catch
            {
            }
            finally
            {
                launchedProc.Dispose();
            }
        }

        if (!waitForWindow)
        {
            sw.Stop();
            var quickDto = new LaunchAppToolResponse(
                Status: OperationStatus.Ok,
                Reason: ErrorCode.None,
                OperationId: opId,
                WindowRef: null,
                Window: null,
                Pid: launchedPid > 0 ? launchedPid : null,
                LaunchedPath: resolved.FilePath,
                ReusedExisting: false,
                ElapsedMs: sw.Elapsed.TotalMilliseconds,
                Detail: $"已拉起 '{resolvedExeName}' (pid={launchedPid})。");
            _auditLogger.Log("launch_app", opId, null, "launch_app", null, null, false,
                nameof(OperationStatus.Ok), nameof(ErrorCode.None), sw.Elapsed.TotalMilliseconds, $"pid={launchedPid}");
            return (CompactFormatter.ToToolResult(quickDto), quickDto);
        }

        int effectiveTimeoutMs = Math.Clamp(timeoutMs > 0 ? timeoutMs : 15000, 500, 60000);
        WindowSummary? matchedWindow = null;

        while (sw.ElapsedMilliseconds < effectiveTimeoutMs)
        {
            ct.ThrowIfCancellationRequested();

            IReadOnlyList<WindowSummary> current = _registry.ListWindows(
                null, includeUnauthorized: false, _policy, includeProfile: true, _admissions);

            matchedWindow = FindMatchingWindowForLaunch(
                current,
                baselineRefs,
                launchedPid,
                launchedStartTicks,
                resolved.ExpectedExeNames,
                windowFilter);

            if (matchedWindow is not null)
            {
                break;
            }

            await Task.Delay(50, ct).ConfigureAwait(false);
        }

        // 若单实例应用复用已有窗口未产生新 HWND，超时前再尝试匹配现有同类窗口
        if (matchedWindow is null)
        {
            IReadOnlyList<WindowSummary> fallbackCurrent = _registry.ListWindows(
                null, includeUnauthorized: false, _policy, includeProfile: true, _admissions);
            matchedWindow = FindMatchingWindowForLaunch(
                fallbackCurrent,
                existingWindowRefs: null,
                launchedPid,
                launchedStartTicks,
                resolved.ExpectedExeNames,
                windowFilter);
        }

        sw.Stop();
        if (matchedWindow is null)
        {
            // A-8：pid<=0 且缺少 expectedExeNames 与 windowFilter 时绝不盲绑任意新弹窗，改为返回候选窗口提示调用方补充 windowFilter
            if (launchedPid <= 0 && resolved.ExpectedExeNames.Count == 0 && string.IsNullOrWhiteSpace(windowFilter))
            {
                IReadOnlyList<WindowSummary> newCandidates = _registry
                    .ListWindows(null, includeUnauthorized: false, _policy, includeProfile: false)
                    .Where(w => !baselineRefs.Contains(w.WindowRef.Value))
                    .Take(5)
                    .ToArray();
                if (newCandidates.Count > 0)
                {
                    string candSummary = string.Join(", ", newCandidates.Select(c => $"{c.WindowRef}({c.ExeName}:{c.Title})"));
                    return BuildLaunchAppFailure(opId, OperationStatus.Rejected, ErrorCode.ERR_AMBIGUOUS_TARGET,
                        sw.Elapsed.TotalMilliseconds,
                        $"已启动 '{resolvedExeName}' (pid=0)，由于缺少明确进程标识且未提供 windowFilter，拒绝自动盲绑新窗口。候选新窗: {candSummary}；请补充 windowFilter 后重试。");
                }
            }

            return BuildLaunchAppFailure(opId, OperationStatus.Failed, ErrorCode.ERR_WINDOW_NOT_FOUND,
                sw.Elapsed.TotalMilliseconds, $"已启动 '{resolvedExeName}' (pid={launchedPid})，但在 {effectiveTimeoutMs}ms 内未检测到匹配的新窗口。");
        }

        var okDto = new LaunchAppToolResponse(
            Status: OperationStatus.Ok,
            Reason: ErrorCode.None,
            OperationId: opId,
            WindowRef: matchedWindow.WindowRef,
            Window: matchedWindow,
            Pid: launchedPid > 0 ? launchedPid : null,
            LaunchedPath: resolved.FilePath,
            ReusedExisting: false,
            ElapsedMs: sw.Elapsed.TotalMilliseconds,
            Detail: $"已启动 '{resolvedExeName}' 并定位到窗口 {matchedWindow.WindowRef} ({matchedWindow.ExeName})。");

        _auditLogger.Log("launch_app", opId, matchedWindow.WindowRef.Value, "launch_app", null, null, false,
            nameof(OperationStatus.Ok), nameof(ErrorCode.None), sw.Elapsed.TotalMilliseconds,
            $"exe={matchedWindow.ExeName};pid={launchedPid}");
        return (CompactFormatter.ToToolResult(okDto), okDto);
    }

    internal WindowSummary? FindMatchingWindowForLaunch(
        IReadOnlyList<WindowSummary> currentWindows,
        HashSet<string>? existingWindowRefs,
        int launchedPid,
        long launchedStartTicks,
        IReadOnlyList<string> expectedExeNames,
        string? windowFilter) =>
        ShortcutAndLaunchTargetResolver.MatchWindowForLaunch(
            currentWindows,
            existingWindowRefs,
            launchedPid,
            launchedStartTicks,
            expectedExeNames,
            windowFilter,
            resolveWindowIdentity: launchedPid > 0
                ? wref => _registry.TryResolve(wref, out WindowIdentity? id, out _) ? id : null
                : null);

    private (CallToolResult ToolResult, LaunchAppToolResponse Dto) BuildLaunchAppFailure(
        string opId,
        OperationStatus status,
        ErrorCode error,
        double durationMs,
        string detail)
    {
        string safe = SanitizeMcpDiagnosticText(detail);
        var dto = new LaunchAppToolResponse(
            Status: status,
            Reason: error,
            OperationId: opId,
            WindowRef: null,
            Window: null,
            Pid: null,
            LaunchedPath: null,
            ReusedExisting: false,
            ElapsedMs: durationMs,
            Detail: safe);
        _auditLogger.Log("launch_app", opId, null, "launch_app", null, null, false,
            status.ToString(), error.ToString(), durationMs, SanitizeAuditDetail(safe));
        return (CompactFormatter.ToToolResult(dto), dto);
    }
}
