using System.Diagnostics;
using System.Text.Json;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;

namespace PhantomWin.Probe.Matrix;

internal static class ProbePathLocator
{
    public static string FindRepoRoot()
    {
        string?[] candidates = [AppContext.BaseDirectory, Directory.GetCurrentDirectory()];
        foreach (string? start in candidates)
        {
            if (string.IsNullOrWhiteSpace(start))
            {
                continue;
            }

            DirectoryInfo? dir = new(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "PhantomWin.sln")))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        throw new DirectoryNotFoundException("未找到仓库根目录 (PhantomWin.sln)。");
    }

    public static string ResolveProbeExe()
    {
        string current = Environment.ProcessPath ?? string.Empty;
        if (File.Exists(current) && Path.GetFileNameWithoutExtension(current).Equals("PhantomWin.Probe", StringComparison.OrdinalIgnoreCase))
        {
            return current;
        }

        string repoRoot = FindRepoRoot();
        string releaseExe = Path.Combine(repoRoot, "tools", "PhantomWin.Probe", "bin", "Release", "net10.0-windows10.0.26100.0", "PhantomWin.Probe.exe");
        if (File.Exists(releaseExe))
        {
            return releaseExe;
        }

        string debugExe = Path.Combine(repoRoot, "tools", "PhantomWin.Probe", "bin", "Debug", "net10.0-windows10.0.26100.0", "PhantomWin.Probe.exe");
        if (File.Exists(debugExe))
        {
            return debugExe;
        }

        throw new FileNotFoundException("找不到 PhantomWin.Probe.exe。");
    }

    public static string ResolveFixtureExe(string fixtureName)
    {
        string repoRoot = FindRepoRoot();
        string releaseExe = Path.Combine(repoRoot, "tests", "Fixtures", $"Fixture.{fixtureName}", "bin", "Release", "net10.0-windows10.0.26100.0", $"Fixture.{fixtureName}.exe");
        if (File.Exists(releaseExe))
        {
            return releaseExe;
        }

        string debugExe = Path.Combine(repoRoot, "tests", "Fixtures", $"Fixture.{fixtureName}", "bin", "Debug", "net10.0-windows10.0.26100.0", $"Fixture.{fixtureName}.exe");
        if (File.Exists(debugExe))
        {
            return debugExe;
        }

        throw new FileNotFoundException($"找不到测试夹具 Fixture.{fixtureName}.exe: {releaseExe}");
    }
}

internal sealed class ManagedProcessSession : IDisposable
{
    public Process Process { get; }
    public string StopFile { get; }
    public string? ReadyFile { get; }
    public string? EventsFile { get; }

    private ManagedProcessSession(Process process, string stopFile, string? readyFile, string? eventsFile)
    {
        Process = process;
        StopFile = stopFile;
        ReadyFile = readyFile;
        EventsFile = eventsFile;
    }

    public static ManagedProcessSession StartFixture(
        string fixtureName,
        string workDir,
        string title,
        string dpi = "pmv2",
        string state = "normal",
        string bounds = "100,100,800,600",
        string behavior = "none",
        bool autoTrigger = false,
        bool captureEvents = false)
    {
        Directory.CreateDirectory(workDir);
        string exe = ProbePathLocator.ResolveFixtureExe(fixtureName);
        string readyFile = Path.Combine(workDir, $"{fixtureName}.ready.json");
        string stopFile = Path.Combine(workDir, $"{fixtureName}.stop");
        string? eventsFile = captureEvents ? Path.Combine(workDir, $"{fixtureName}.events.jsonl") : null;

        TryDelete(readyFile);
        TryDelete(stopFile);
        if (eventsFile is not null)
        {
            TryDelete(eventsFile);
        }

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? workDir
        };

        psi.ArgumentList.Add("--title");
        psi.ArgumentList.Add(title);
        psi.ArgumentList.Add("--ready-file");
        psi.ArgumentList.Add(readyFile);
        psi.ArgumentList.Add("--stop-file");
        psi.ArgumentList.Add(stopFile);
        psi.ArgumentList.Add("--dpi");
        psi.ArgumentList.Add(dpi);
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

        Process proc = Process.Start(psi) ?? throw new InvalidOperationException($"无法启动夹具 {fixtureName}");
        return new ManagedProcessSession(proc, stopFile, readyFile, eventsFile);
    }

    public static ManagedProcessSession StartWitness(string workDir, string jsonlPath, int heartbeatMs = 25, int tailMs = 2000)
    {
        Directory.CreateDirectory(workDir);
        string exe = ProbePathLocator.ResolveProbeExe();
        string stopFile = Path.Combine(workDir, "witness.stop");
        TryDelete(jsonlPath);
        TryDelete(stopFile);

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            WorkingDirectory = workDir
        };
        psi.ArgumentList.Add("witness");
        psi.ArgumentList.Add("--out");
        psi.ArgumentList.Add(jsonlPath);
        psi.ArgumentList.Add("--stop-file");
        psi.ArgumentList.Add(stopFile);
        psi.ArgumentList.Add("--heartbeat-ms");
        psi.ArgumentList.Add(heartbeatMs.ToString());
        psi.ArgumentList.Add("--tail-ms");
        psi.ArgumentList.Add(tailMs.ToString());

        Process proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 witness 进程");
        return new ManagedProcessSession(proc, stopFile, null, jsonlPath);
    }

    public ReadyFilePayload WaitForReady(int timeoutMs = 10000)
    {
        if (ReadyFile is null)
        {
            throw new InvalidOperationException("当前会话无 ReadyFile");
        }

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (Process.HasExited)
            {
                throw new InvalidOperationException($"夹具进程提前退出 (ExitCode={Process.ExitCode})");
            }

            if (File.Exists(ReadyFile))
            {
                try
                {
                    string json = File.ReadAllText(ReadyFile);
                    ReadyFilePayload? payload = JsonSerializer.Deserialize(json, ProbeLocalJsonContext.Default.ReadyFilePayload);
                    if (payload is not null && payload.Hwnd != 0)
                    {
                        return payload;
                    }
                }
                catch
                {
                    // 文件可能正处于替换窗口期
                }
            }

            Thread.Sleep(25);
        }

        throw new TimeoutException($"等待 ReadyFile 超时 ({timeoutMs} ms): {ReadyFile}");
    }

    public ReadyFilePayload? TryReadCurrentReady()
    {
        if (ReadyFile is null || !File.Exists(ReadyFile))
        {
            return null;
        }

        try
        {
            string json = File.ReadAllText(ReadyFile);
            return JsonSerializer.Deserialize(json, ProbeLocalJsonContext.Default.ReadyFilePayload);
        }
        catch
        {
            return null;
        }
    }

    public void RequestStopAndWait(int timeoutMs = 6000)
    {
        try
        {
            File.WriteAllText(StopFile, "stop");
        }
        catch
        {
        }

        if (!Process.HasExited)
        {
            if (!Process.WaitForExit(timeoutMs))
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

    public static List<GuardEventRecord> ReadWitnessEvents(string jsonlPath)
    {
        var list = new List<GuardEventRecord>();
        if (!File.Exists(jsonlPath))
        {
            return list;
        }

        foreach (string line in File.ReadLines(jsonlPath))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            GuardEventRecord? rec = JsonSerializer.Deserialize(line, PhantomWinJsonContext.Default.GuardEventRecord);
            if (rec is not null)
            {
                list.Add(rec);
            }
        }

        return list;
    }

    public static List<SentinelEventDto> ReadSentinelEvents(string? eventsPath)
    {
        var list = new List<SentinelEventDto>();
        if (string.IsNullOrWhiteSpace(eventsPath) || !File.Exists(eventsPath))
        {
            return list;
        }

        foreach (string line in File.ReadLines(eventsPath))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            SentinelEventDto? rec = JsonSerializer.Deserialize(line, ProbeLocalJsonContext.Default.SentinelEventDto);
            if (rec is not null)
            {
                list.Add(rec);
            }
        }

        return list;
    }

    public void Dispose()
    {
        RequestStopAndWait(2500);
        Process.Dispose();
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}
