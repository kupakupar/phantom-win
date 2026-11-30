using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Identity;
using PhantomWin.Policy;

namespace PhantomWin.Tests.E2E;

/// <summary>
/// E2E 隔离沙箱与被测夹具进程管理器：
/// 1. 在临时目录隔离 PHANTOMWIN_POLICY_PATH / PHANTOMWIN_LEARNED_PATH / PHANTOMWIN_LEDGER_DIR / PHANTOMWIN_WORKER_PATH；
/// 2. 启停 Fixture.Sentinel / Fixture.Wpf / Fixture.WinForms / Fixture.Win32Raw 并等待 ReadyFile；
/// 3. 读取 Sentinel 事件日志并检测当前是否位于真实交互桌面（WinSta0\Default）。
/// </summary>
public sealed class E2ETestSandbox : IAsyncDisposable, IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions FixtureJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly List<FixtureProcessSession> _fixtures = [];
    private int _policyRevision;
    private bool _disposed;

    public E2ETestSandbox()
    {
        RepoRoot = TestPathLocator.FindRepoRoot();
        HostExePath = TestPathLocator.ResolveBinary(
            RepoRoot,
            Path.Combine("src", "PhantomWin.Host"),
            "PhantomWin.Host.exe");
        WorkerExePath = TestPathLocator.ResolveBinary(
            RepoRoot,
            Path.Combine("src", "PhantomWin.Worker"),
            "PhantomWin.Worker.exe");

        RootDir = Path.Combine(Path.GetTempPath(), $"PhantomWin.E2E.{Guid.NewGuid():N}");
        PolicyPath = Path.Combine(RootDir, "policy.json");
        LearnedPath = Path.Combine(RootDir, "learned.json");
        LedgerDir = Path.Combine(RootDir, "ledger");
        FixturesDir = Path.Combine(RootDir, "fixtures");

        Directory.CreateDirectory(RootDir);
        Directory.CreateDirectory(LedgerDir);
        Directory.CreateDirectory(FixturesDir);

        WritePolicy([]);
    }

    public string RepoRoot { get; }
    public string HostExePath { get; }
    public string WorkerExePath { get; }
    public string RootDir { get; }
    public string PolicyPath { get; }
    public string LearnedPath { get; }
    public string LedgerDir { get; }
    public string FixturesDir { get; }

    public string CurrentDesktopName => WindowEnumerator.GetCurrentDesktopName();

    public bool IsInteractiveDefaultDesktop =>
        string.Equals(CurrentDesktopName, "Default", StringComparison.OrdinalIgnoreCase);

    public Dictionary<string, string?> BuildHostEnvironmentVariables() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["PHANTOMWIN_POLICY_PATH"] = PolicyPath,
        ["PHANTOMWIN_LEARNED_PATH"] = LearnedPath,
        ["PHANTOMWIN_LEDGER_DIR"] = LedgerDir,
        ["PHANTOMWIN_WORKER_PATH"] = WorkerExePath
    };

    public void WritePolicy(params PolicyRule[] rules)
    {
        var doc = new PolicyDocument
        {
            SchemaVersion = "1.0",
            Rules = rules
        };
        string json = JsonSerializer.Serialize(doc, PolicyJsonContext.Default.PolicyDocument);
        string tempPath = Path.Combine(RootDir, $"policy.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(tempPath, json, Utf8NoBom);
        File.Move(tempPath, PolicyPath, overwrite: true);

        // 确保热重载判定（LastWriteTimeUtc）在同毫秒快速连续重写时也能可靠递增。
        int rev = Interlocked.Increment(ref _policyRevision);
        File.SetLastWriteTimeUtc(PolicyPath, DateTime.UtcNow.AddMilliseconds(rev * 20));
    }

    public static PolicyRule AllowReadWrite(
        string exeName,
        bool allowUnverified = false,
        bool allowCapture = false,
        params string[] confirmKeywords) => new()
    {
        ExeName = exeName,
        Scope = AuthorizationScope.ReadWrite,
        AllowCapture = allowCapture,
        AllowUnverified = allowUnverified,
        Enabled = true,
        ConfirmKeywords = confirmKeywords
    };

    public static PolicyRule AllowReadOnly(string exeName) => new()
    {
        ExeName = exeName,
        Scope = AuthorizationScope.ReadOnly,
        AllowCapture = false,
        AllowUnverified = false,
        Enabled = true,
        ConfirmKeywords = []
    };

    public async Task<FixtureProcessSession> StartSentinelAsync(
        string title,
        string bounds = "60,60,960,720",
        bool captureEvents = true,
        CancellationToken ct = default)
    {
        FixtureProcessSession session = await StartFixtureAsync(
            fixtureName: "Sentinel",
            title: title,
            state: "normal",
            bounds: bounds,
            behavior: "none",
            autoTrigger: false,
            captureEvents: captureEvents,
            ct: ct);

        // 等待 Sentinel 前景/创建事件稳定后再挂载目标夹具。
        await Task.Delay(200, ct);
        return session;
    }

    public async Task<FixtureProcessSession> StartFixtureAsync(
        string fixtureName,
        string title,
        string state = "normal",
        string bounds = "100,100,800,600",
        string behavior = "none",
        bool autoTrigger = false,
        bool captureEvents = false,
        string dpi = "pmv2",
        CancellationToken ct = default)
    {
        string exePath = TestPathLocator.ResolveBinary(
            RepoRoot,
            Path.Combine("tests", "Fixtures", $"Fixture.{fixtureName}"),
            $"Fixture.{fixtureName}.exe");

        string instanceDir = Path.Combine(FixturesDir, $"{fixtureName}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(instanceDir);

        string readyFile = Path.Combine(instanceDir, "ready.json");
        string stopFile = Path.Combine(instanceDir, "stop.signal");
        string? eventsFile = captureEvents ? Path.Combine(instanceDir, "events.jsonl") : null;

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? instanceDir
        };

        psi.ArgumentList.Add("--title");
        psi.ArgumentList.Add(title);
        psi.ArgumentList.Add("--ready-file");
        psi.ArgumentList.Add(readyFile);
        psi.ArgumentList.Add("--stop-file");
        psi.ArgumentList.Add(stopFile);
        psi.ArgumentList.Add("--dpi");
        psi.ArgumentList.Add(string.IsNullOrWhiteSpace(dpi) ? "pmv2" : dpi);
        psi.ArgumentList.Add("--state");
        psi.ArgumentList.Add(state);
        psi.ArgumentList.Add("--bounds");
        psi.ArgumentList.Add(bounds);
        psi.ArgumentList.Add("--behavior");
        psi.ArgumentList.Add(behavior);

        if (autoTrigger)
        {
            psi.ArgumentList.Add("--auto-trigger");
        }

        if (eventsFile is not null)
        {
            psi.ArgumentList.Add("--events-file");
            psi.ArgumentList.Add(eventsFile);
        }

        Process proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动夹具进程 Fixture.{fixtureName}: {exePath}");

        var session = new FixtureProcessSession(fixtureName, title, proc, readyFile, stopFile, eventsFile, FixtureJsonOptions);
        _fixtures.Add(session);
        await session.WaitForReadyAsync(ct: ct);
        return session;
    }

    public static HashSet<int> SnapshotWorkerPids()
    {
        var pids = new HashSet<int>();
        foreach (Process p in Process.GetProcessesByName("PhantomWin.Worker"))
        {
            using (p)
            {
                pids.Add(p.Id);
            }
        }

        return pids;
    }

    public static List<Process> FindNewWorkerProcesses(IReadOnlySet<int> baselinePids)
    {
        var list = new List<Process>();
        foreach (Process p in Process.GetProcessesByName("PhantomWin.Worker"))
        {
            if (!baselinePids.Contains(p.Id))
            {
                list.Add(p);
            }
            else
            {
                p.Dispose();
            }
        }

        return list;
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        for (int i = _fixtures.Count - 1; i >= 0; i--)
        {
            try
            {
                _fixtures[i].Dispose();
            }
            catch
            {
            }
        }

        _fixtures.Clear();

        if (Directory.Exists(RootDir))
        {
            try
            {
                Directory.Delete(RootDir, recursive: true);
            }
            catch
            {
            }
        }
    }
}

public sealed class FixtureProcessSession : IAsyncDisposable, IDisposable
{
    private readonly JsonSerializerOptions _jsonOptions;
    private int _disposed;

    internal FixtureProcessSession(
        string fixtureName,
        string title,
        Process process,
        string readyFile,
        string stopFile,
        string? eventsFile,
        JsonSerializerOptions jsonOptions)
    {
        FixtureName = fixtureName;
        Title = title;
        Process = process;
        ReadyFile = readyFile;
        StopFile = stopFile;
        EventsFile = eventsFile;
        _jsonOptions = jsonOptions;
    }

    public string FixtureName { get; }
    public string Title { get; }
    public Process Process { get; }
    public string ReadyFile { get; }
    public string StopFile { get; }
    public string? EventsFile { get; }
    public FixtureReadyPayload? ReadyPayload { get; private set; }

    public async Task<FixtureReadyPayload> WaitForReadyAsync(int timeoutMs = 12000, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();

            if (Process.HasExited)
            {
                throw new InvalidOperationException(
                    $"夹具 {FixtureName} ('{Title}') 在就绪前意外退出，ExitCode={Process.ExitCode}");
            }

            if (File.Exists(ReadyFile))
            {
                try
                {
                    string json = await File.ReadAllTextAsync(ReadyFile, ct).ConfigureAwait(false);
                    FixtureReadyPayload? parsed = JsonSerializer.Deserialize<FixtureReadyPayload>(json, _jsonOptions);
                    if (parsed is not null && parsed.Hwnd != 0)
                    {
                        ReadyPayload = parsed;
                        return parsed;
                    }
                }
                catch (IOException)
                {
                }
                catch (JsonException)
                {
                }
            }

            await Task.Delay(25, ct).ConfigureAwait(false);
        }

        throw new TimeoutException($"等待夹具 {FixtureName} ('{Title}') ReadyFile 超时 ({timeoutMs}ms): {ReadyFile}");
    }

    public List<FixtureEventEntry> ReadEvents()
    {
        var result = new List<FixtureEventEntry>();
        if (string.IsNullOrWhiteSpace(EventsFile) || !File.Exists(EventsFile))
        {
            return result;
        }

        using var stream = new FileStream(EventsFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            FixtureEventEntry? item = JsonSerializer.Deserialize<FixtureEventEntry>(line, _jsonOptions);
            if (item is not null)
            {
                result.Add(item);
            }
        }

        return result;
    }

    public async Task StopAndWaitAsync(int timeoutMs = 6000)
    {
        try
        {
            if (!File.Exists(StopFile))
            {
                await File.WriteAllTextAsync(StopFile, "stop").ConfigureAwait(false);
            }
        }
        catch
        {
        }

        if (!Process.HasExited)
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            try
            {
                await Process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    Process.Kill(entireProcessTree: true);
                    Process.WaitForExit(2000);
                }
                catch
                {
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await StopAndWaitAsync(3000).ConfigureAwait(false);
        }
        finally
        {
            Process.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (!File.Exists(StopFile))
            {
                File.WriteAllText(StopFile, "stop");
            }
        }
        catch
        {
        }

        try
        {
            if (!Process.HasExited && !Process.WaitForExit(3000))
            {
                Process.Kill(entireProcessTree: true);
                Process.WaitForExit(2000);
            }
        }
        catch
        {
        }
        finally
        {
            Process.Dispose();
        }
    }
}

public sealed record FixtureReadyBounds(int Left, int Top, int Right, int Bottom);

public sealed record FixtureReadyPoint(int X, int Y);

public sealed record FixtureReadySize(int Width, int Height);

public sealed record FixtureReadyRect(int X, int Y, int Width, int Height);

public sealed record FixtureCanvasMarker(string Name, FixtureReadyRect ClientRect, FixtureReadyRect ScreenRect);

public sealed record FixtureCanvasExpectedText(string Text, FixtureReadyRect ClientRect, FixtureReadyRect ScreenRect);

public sealed record FixtureReadyPayload(
    int Pid,
    long Hwnd,
    string Title,
    int Dpi,
    string Behavior,
    FixtureReadyBounds? Bounds = null,
    FixtureReadyPoint? ClientOrigin = null,
    FixtureReadySize? ClientSize = null,
    IReadOnlyList<FixtureCanvasMarker>? Markers = null,
    IReadOnlyList<FixtureCanvasExpectedText>? ExpectedTexts = null);

public sealed record FixtureEventEntry(
    string TsUtc,
    long MonoUs,
    string Msg,
    long Hwnd);

internal static class TestPathLocator
{
    public static string FindRepoRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(start))
            {
                continue;
            }

            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "PhantomWin.sln")))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        throw new DirectoryNotFoundException("无法定位包含 PhantomWin.sln 的仓库根目录。");
    }

    public static string ResolveBinary(string repoRoot, string projectRelativeDir, string exeFileName)
    {
        string sibling = Path.Combine(AppContext.BaseDirectory, exeFileName);
        if (File.Exists(sibling))
        {
            return sibling;
        }

        string projectDir = Path.Combine(repoRoot, projectRelativeDir);
        string[] configs = DetectConfigOrder();

        foreach (string config in configs)
        {
            string[] candidates =
            [
                Path.Combine(projectDir, "bin", config, "net10.0-windows10.0.26100.0", exeFileName),
                Path.Combine(projectDir, "bin", "x64", config, "net10.0-windows10.0.26100.0", exeFileName),
                Path.Combine(projectDir, "bin", config, "net10.0-windows10.0.26100.0", "win-x64", exeFileName)
            ];

            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        throw new FileNotFoundException($"无法定位可执行文件 {exeFileName}（搜索基准目录：{projectDir}）。");
    }

    private static string[] DetectConfigOrder()
    {
        string marker = $"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}";
        return AppContext.BaseDirectory.Contains(marker, StringComparison.OrdinalIgnoreCase)
            ? ["Release", "Debug"]
            : ["Debug", "Release"];
    }
}
