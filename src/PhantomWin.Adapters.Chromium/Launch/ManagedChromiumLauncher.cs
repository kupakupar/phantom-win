using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using PhantomWin.Adapters.Chromium.Cdp;
using PhantomWin.Contracts.Errors;

namespace PhantomWin.Adapters.Chromium.Launch;

/// <summary>受控 Chromium 实例启动配置。</summary>
public sealed record ChromiumLaunchOptions
{
    public string? ExecutablePath { get; init; }
    public string? ExpectedPhysicalExecutablePath { get; init; }
    public string? ExpectedSha256 { get; init; }
    public bool RequireStandardInstallLocation { get; init; } = false;
    public string? ProfileRootDirectory { get; init; }
    public string? ExplicitProfileDirectory { get; init; }
    public Uri? InitialUrl { get; init; }
    public bool PreferPipe { get; init; } = true;
    public bool FallbackToLoopbackPort { get; init; } = false;
    public bool Headless { get; init; }
    public IReadOnlyList<string> ExtraArguments { get; init; } = [];
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(3);
}

/// <summary>
/// 显式托管 Chromium 启动元数据：
/// 始终标注 <see cref="MayAffectForeground"/>=<c>true</c> 与 <see cref="CountsAgainstZeroIntrusion"/>=<c>false</c>。
/// </summary>
public sealed record ManagedLaunchMetadata(
    bool MayAffectForeground,
    bool CountsAgainstZeroIntrusion,
    CdpTransportMode TransportMode,
    int ProcessId,
    string ProfileDirectory,
    Uri? LoopbackDebuggerUri,
    int? LoopbackPort,
    IReadOnlyList<string> EffectiveArguments,
    DateTimeOffset LaunchedAtUtc);

/// <summary>跟踪当前已注册托管浏览器 PID，供宿主 <c>WindowRegistry</c> 区分托管与非托管浏览器。</summary>
public sealed class ManagedBrowserTracker
{
    private readonly ConcurrentDictionary<int, ManagedLaunchMetadata> _activePids = new();

    public void Register(ManagedLaunchMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        if (metadata.ProcessId > 0)
        {
            _activePids[metadata.ProcessId] = metadata;
        }
    }

    public void Unregister(int processId)
    {
        if (processId > 0)
        {
            _activePids.TryRemove(processId, out _);
        }
    }

    public bool IsManagedProcess(int pid) => pid > 0 && _activePids.ContainsKey(pid);

    public IReadOnlyList<ManagedLaunchMetadata> GetActiveSessions() => _activePids.Values.ToArray();
}

/// <summary>已激活的托管 Chromium 会话，销毁时确保关闭调试通道、彻底回收进程树并删除临时 Profile。</summary>
public sealed class ManagedChromiumSession : IAsyncDisposable, IDisposable
{
    private readonly LaunchedProcessHandle _processHandle;
    private readonly ManagedBrowserTracker? _tracker;
    private readonly TimeSpan _shutdownTimeout;
    private int _disposed;

    internal ManagedChromiumSession(
        ManagedLaunchMetadata metadata,
        LaunchedProcessHandle processHandle,
        ManagedBrowserTracker? tracker,
        TimeSpan shutdownTimeout)
    {
        Metadata = metadata;
        _processHandle = processHandle;
        _tracker = tracker;
        _shutdownTimeout = shutdownTimeout;
    }

    public ManagedLaunchMetadata Metadata { get; }

    public CdpPipeClient Client => _processHandle.Client;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public bool HasExited => _processHandle.HasExited;

    public bool ExitConfirmed => _processHandle.ExitConfirmed;

    public async Task ShutdownAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _processHandle.ShutdownAsync(_shutdownTimeout, ct).ConfigureAwait(false);
        await DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _tracker?.Unregister(Metadata.ProcessId);

        try
        {
            await _processHandle.ShutdownAsync(_shutdownTimeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }

        await _processHandle.DisposeAsync().ConfigureAwait(false);
        await ManagedChromiumLauncher.DeleteProfileDirectoryBestEffortAsync(Metadata.ProfileDirectory).ConfigureAwait(false);
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}

/// <summary>
/// 显式托管 Chromium 启动器（裁决 #14）：
/// 1. 强制使用独立临时 <c>--user-data-dir</c> profile，绝不复用浏览器默认 profile，退出即安全清理；
/// 2. 强制附带 <c>--disable-features=CalculateNativeWinOcclusion</c>；
/// 3. 优先 <c>--remote-debugging-pipe</c> 匿名管道模式，失败或禁用时回退至 <c>127.0.0.1</c> 随机空闲端口；
/// 4. 记录并显式返回 <c>mayAffectForeground=true</c> 元数据且永不计入零侵入门禁；
/// 5. 销毁时保证托管浏览器进程树与调试通道完全回收无孤儿进程。
/// </summary>
public sealed class ManagedChromiumLauncher
{
    public const string OcclusionDisableFeature = "CalculateNativeWinOcclusion";

    private readonly IChromiumProcessBackend _backend;
    private readonly ManagedBrowserTracker? _tracker;

    public ManagedChromiumLauncher(
        IChromiumProcessBackend? backend = null,
        ManagedBrowserTracker? tracker = null)
    {
        _backend = backend ?? new Win32ChromiumProcessBackend();
        _tracker = tracker;
    }

    /// <summary>启动受控 Chromium 实例并返回带完整生命周期回收的托管会话。</summary>
    public async Task<ManagedChromiumSession> LaunchAsync(
        ChromiumLaunchOptions options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ct.ThrowIfCancellationRequested();

        string executablePath = ResolveExecutablePath(options.ExecutablePath);
        string profileDir = CreateIsolatedProfileDirectory(options);

        try
        {
            if (options.PreferPipe)
            {
                IReadOnlyList<string> pipeArgs = BuildArguments(profileDir, CdpTransportMode.Pipe, loopbackPort: null, options);
                try
                {
                    LaunchedProcessHandle handle = await _backend.StartWithPipeAsync(
                        executablePath,
                        pipeArgs,
                        options.ExpectedPhysicalExecutablePath,
                        options.ExpectedSha256,
                        options.RequireStandardInstallLocation,
                        ct).ConfigureAwait(false);
                    return RegisterSession(handle, CdpTransportMode.Pipe, profileDir, loopbackPort: null, pipeArgs, options.ShutdownTimeout);
                }
                catch (Exception) when (options.FallbackToLoopbackPort && !ct.IsCancellationRequested)
                {
                    // Pipe 通道不可用时安全清理并自动回退到 127.0.0.1 动态端口模式。
                }
            }

            if (!options.PreferPipe && !options.FallbackToLoopbackPort)
            {
                throw new CdpException(ErrorCode.ERR_NOT_AUTHORIZED, "已禁用 Pipe 且禁止回退到回环端口模式。");
            }

            int requestedPort = _backend.SupportsDynamicZeroPort ? 0 : AllocateLoopbackEphemeralPort();
            IReadOnlyList<string> portArgs = BuildArguments(profileDir, CdpTransportMode.WebSocket, requestedPort, options);
            LaunchedProcessHandle portHandle = await _backend.StartWithLoopbackPortAsync(
                executablePath,
                portArgs,
                requestedPort,
                options.StartupTimeout,
                options.ExpectedPhysicalExecutablePath,
                options.ExpectedSha256,
                options.RequireStandardInstallLocation,
                ct).ConfigureAwait(false);

            int? boundPort = portHandle.LoopbackDebuggerUri is { IsDefaultPort: false } uri
                ? uri.Port
                : (requestedPort > 0 ? requestedPort : null);
            return RegisterSession(portHandle, CdpTransportMode.WebSocket, profileDir, boundPort, portArgs, options.ShutdownTimeout);
        }
        catch
        {
            await DeleteProfileDirectoryBestEffortAsync(profileDir).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>组装规范化的 Chromium 启动参数（强制独立 user-data-dir 与禁用遮挡降帧）。</summary>
    public static IReadOnlyList<string> BuildArguments(
        string profileDirectory,
        CdpTransportMode mode,
        int? loopbackPort,
        ChromiumLaunchOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectory);
        ArgumentNullException.ThrowIfNull(options);
        ValidateNotDefaultBrowserProfile(profileDirectory);

        var disabledFeatures = new List<string>();
        var seenFeatures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var preservedExtras = new List<string>();

        foreach (string rawArg in options.ExtraArguments)
        {
            if (string.IsNullOrWhiteSpace(rawArg))
            {
                continue;
            }

            string trimmed = rawArg.Trim();
            if (trimmed.StartsWith("--user-data-dir=", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(trimmed, "--user-data-dir", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("--remote-debugging-pipe", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("--remote-debugging-port", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("--remote-debugging-address", StringComparison.OrdinalIgnoreCase))
            {
                // 调试通道与隔离 Profile 参数由启动器独占控制，不允许外部覆写。
                continue;
            }

            const string disableFeaturesPrefix = "--disable-features=";
            if (trimmed.StartsWith(disableFeaturesPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string featureList = trimmed[disableFeaturesPrefix.Length..];
                foreach (string feature in featureList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (seenFeatures.Add(feature))
                    {
                        disabledFeatures.Add(feature);
                    }
                }

                continue;
            }

            preservedExtras.Add(trimmed);
        }

        if (seenFeatures.Add(OcclusionDisableFeature))
        {
            disabledFeatures.Add(OcclusionDisableFeature);
        }

        var args = new List<string>
        {
            $"--user-data-dir={profileDirectory}",
            $"--disable-features={string.Join(',', disabledFeatures)}",
            "--no-first-run",
            "--no-default-browser-check",
            "--disable-backgrounding-occluded-windows",
            "--disable-extensions",
            "--disable-component-extensions-with-background-pages",
            "--disable-sync",
            "--disable-default-apps",
            "--disable-background-networking",
            "--no-service-autorun",
            "--metrics-recording-only",
            "--password-store=basic",
            "--use-mock-keychain"
        };

        if (mode == CdpTransportMode.Pipe)
        {
            args.Add("--remote-debugging-pipe");
        }
        else
        {
            if (loopbackPort is null or < 0 or > 65535)
            {
                throw new ArgumentOutOfRangeException(nameof(loopbackPort), loopbackPort, "回退端口必须在 0..65535 之间。");
            }

            args.Add($"--remote-debugging-port={loopbackPort.Value}");
            args.Add("--remote-debugging-address=127.0.0.1");
        }

        if (options.Headless &&
            !preservedExtras.Any(a => a.StartsWith("--headless", StringComparison.OrdinalIgnoreCase)))
        {
            args.Add("--headless=new");
        }

        args.AddRange(preservedExtras);

        if (options.InitialUrl is not null)
        {
            args.Add(options.InitialUrl.AbsoluteUri);
        }

        return args;
    }

    /// <summary>在 <c>127.0.0.1</c> 分配一个当前可用的随机空闲 TCP 端口。</summary>
    public static int AllocateLoopbackEphemeralPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>解析浏览器可执行路径；若未指定则探测本机已安装的 Edge 或 Chrome。</summary>
    public static string ResolveExecutablePath(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Path.GetFullPath(explicitPath.Trim());
        }

        string?[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Google", "Chrome", "Application", "chrome.exe")
        ];

        foreach (string? candidate in candidates)
        {
            if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new CdpException(ErrorCode.ERR_WINDOW_NOT_FOUND, "未找到可用的 Chromium/Edge 可执行文件，且未显式指定 ExecutablePath。");
    }

    internal static string CreateIsolatedProfileDirectory(ChromiumLaunchOptions options)
    {
        string profilePath;
        if (!string.IsNullOrWhiteSpace(options.ExplicitProfileDirectory))
        {
            profilePath = Path.GetFullPath(options.ExplicitProfileDirectory.Trim());
        }
        else
        {
            string root = !string.IsNullOrWhiteSpace(options.ProfileRootDirectory)
                ? Path.GetFullPath(options.ProfileRootDirectory.Trim())
                : Path.Combine(Path.GetTempPath(), "PhantomWin", "chromium-profiles");
            profilePath = Path.Combine(root, $"profile-{Guid.NewGuid():N}");
        }

        ValidateNotDefaultBrowserProfile(profilePath);
        Directory.CreateDirectory(profilePath);
        return profilePath;
    }

    internal static void ValidateNotDefaultBrowserProfile(string profileDirectory)
    {
        string normalized = Path.GetFullPath(profileDirectory.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(localAppData))
        {
            return;
        }

        string[] forbiddenDefaults =
        [
            Path.Combine(localAppData, "Google", "Chrome", "User Data"),
            Path.Combine(localAppData, "Microsoft", "Edge", "User Data"),
            Path.Combine(localAppData, "Chromium", "User Data")
        ];

        foreach (string forbidden in forbiddenDefaults)
        {
            string fullForbidden = Path.GetFullPath(forbidden).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(normalized, fullForbidden, StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith(fullForbidden + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new CdpException(
                    ErrorCode.ERR_NOT_AUTHORIZED,
                    $"禁止复用浏览器默认 User Data 目录作为托管 Profile: {profileDirectory}");
            }
        }
    }

    internal static async Task DeleteProfileDirectoryBestEffortAsync(string profileDirectory)
    {
        if (string.IsNullOrWhiteSpace(profileDirectory) || !Directory.Exists(profileDirectory))
        {
            return;
        }

        for (int attempt = 0; attempt < 25; attempt++)
        {
            try
            {
                if (!Directory.Exists(profileDirectory))
                {
                    return;
                }

                Directory.Delete(profileDirectory, recursive: true);
                return;
            }
            catch
            {
                if (attempt < 24)
                {
                    await Task.Delay(50).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>在浏览器宿主启动时尽最大努力清理历史异常退出残留的孤立临时 Profile 目录。</summary>
    public static void CleanupOrphanedProfileDirectoriesBestEffort(string? profileRootDirectory = null, TimeSpan? minAge = null)
    {
        string root = !string.IsNullOrWhiteSpace(profileRootDirectory)
            ? Path.GetFullPath(profileRootDirectory.Trim())
            : Path.Combine(Path.GetTempPath(), "PhantomWin", "chromium-profiles");
        if (!Directory.Exists(root))
        {
            return;
        }

        TimeSpan effectiveAge = minAge ?? TimeSpan.FromMinutes(10);
        DateTime thresholdUtc = DateTime.UtcNow - effectiveAge;
        foreach (string dir in Directory.GetDirectories(root, "profile-*"))
        {
            try
            {
                if (Directory.GetLastWriteTimeUtc(dir) <= thresholdUtc)
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private ManagedChromiumSession RegisterSession(
        LaunchedProcessHandle handle,
        CdpTransportMode mode,
        string profileDir,
        int? loopbackPort,
        IReadOnlyList<string> effectiveArgs,
        TimeSpan shutdownTimeout)
    {
        var metadata = new ManagedLaunchMetadata(
            MayAffectForeground: true,
            CountsAgainstZeroIntrusion: false,
            TransportMode: mode,
            ProcessId: handle.ProcessId,
            ProfileDirectory: profileDir,
            LoopbackDebuggerUri: handle.LoopbackDebuggerUri,
            LoopbackPort: loopbackPort,
            EffectiveArguments: effectiveArgs,
            LaunchedAtUtc: DateTimeOffset.UtcNow);

        _tracker?.Register(metadata);
        return new ManagedChromiumSession(metadata, handle, _tracker, shutdownTimeout);
    }
}
