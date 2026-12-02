using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using PhantomWin.Adapters.Chromium.Cdp;
using PhantomWin.Adapters.Chromium.Launch;
using PhantomWin.Contracts.Errors;
using PhantomWin.Core.Identity;
using Xunit;

namespace PhantomWin.Tests.Chromium;

public sealed class ManagedChromiumLauncherTests
{
    [Fact]
    public void BuildArguments_EnforcesIsolatedProfileOcclusionDisableAndDebugTransport()
    {
        string profileDir = Path.Combine(Path.GetTempPath(), "pw-test-profile-1");
        var options = new ChromiumLaunchOptions
        {
            ExecutablePath = @"C:\Mock\msedge.exe",
            InitialUrl = new Uri("http://127.0.0.1:5000/test"),
            ExtraArguments =
            [
                "--user-data-dir=C:\\Hijack\\Default",
                "--remote-debugging-port=9999",
                "--disable-features=Translate,CalculateNativeWinOcclusion,MediaRouter",
                "--mute-audio"
            ]
        };

        IReadOnlyList<string> pipeArgs = ManagedChromiumLauncher.BuildArguments(profileDir, CdpTransportMode.Pipe, null, options);
        Assert.Contains($"--user-data-dir={profileDir}", pipeArgs);
        Assert.DoesNotContain(pipeArgs, a => a.Contains("Hijack", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(pipeArgs, a => a.StartsWith("--remote-debugging-port", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("--remote-debugging-pipe", pipeArgs);
        Assert.Contains("--mute-audio", pipeArgs);
        Assert.Equal("http://127.0.0.1:5000/test", pipeArgs[^1]);

        string? disableFeaturesArg = pipeArgs.SingleOrDefault(a => a.StartsWith("--disable-features=", StringComparison.Ordinal));
        Assert.NotNull(disableFeaturesArg);
        string[] features = disableFeaturesArg!["--disable-features=".Length..].Split(',');
        Assert.Contains("CalculateNativeWinOcclusion", features);
        Assert.Contains("Translate", features);
        Assert.Contains("MediaRouter", features);
        Assert.Equal(features.Length, features.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        IReadOnlyList<string> portArgs = ManagedChromiumLauncher.BuildArguments(profileDir, CdpTransportMode.WebSocket, 41234, options);
        Assert.Contains("--remote-debugging-port=41234", portArgs);
        Assert.Contains("--remote-debugging-address=127.0.0.1", portArgs);
        Assert.DoesNotContain("--remote-debugging-pipe", portArgs);
    }

    [Fact]
    public void BuildArguments_RejectsDefaultChromeAndEdgeUserDataDirectories()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(localAppData))
        {
            return;
        }

        string chromeDefault = Path.Combine(localAppData, "Google", "Chrome", "User Data");
        string edgeDefaultSub = Path.Combine(localAppData, "Microsoft", "Edge", "User Data", "Default");
        var opts = new ChromiumLaunchOptions { ExecutablePath = @"C:\Mock\chrome.exe" };

        CdpException ex1 = Assert.Throws<CdpException>(() =>
            ManagedChromiumLauncher.BuildArguments(chromeDefault, CdpTransportMode.Pipe, null, opts));
        Assert.Equal(ErrorCode.ERR_NOT_AUTHORIZED, ex1.ErrorCode);

        CdpException ex2 = Assert.Throws<CdpException>(() =>
            ManagedChromiumLauncher.BuildArguments(edgeDefaultSub, CdpTransportMode.Pipe, null, opts));
        Assert.Equal(ErrorCode.ERR_NOT_AUTHORIZED, ex2.ErrorCode);
    }

    [Fact]
    public async Task LaunchAsync_PrefersPipeRecordsMetadataAndCleansProfileAndProcessOnDispose()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"pw-launch-test-{Guid.NewGuid():N}");
        var tracker = new ManagedBrowserTracker();
        var backend = new FakeChromiumProcessBackend(failPipe: false);
        var launcher = new ManagedChromiumLauncher(backend, tracker);

        string createdProfileDir;
        await using (ManagedChromiumSession session = await launcher.LaunchAsync(new ChromiumLaunchOptions
        {
            ExecutablePath = @"C:\Mock\msedge.exe",
            ProfileRootDirectory = tempRoot,
            PreferPipe = true,
            FallbackToLoopbackPort = true
        }))
        {
            Assert.True(session.Metadata.MayAffectForeground);
            Assert.False(session.Metadata.CountsAgainstZeroIntrusion);
            Assert.Equal(CdpTransportMode.Pipe, session.Metadata.TransportMode);
            Assert.Null(session.Metadata.LoopbackDebuggerUri);
            Assert.True(tracker.IsManagedProcess(session.Metadata.ProcessId));

            createdProfileDir = session.Metadata.ProfileDirectory;
            Assert.True(Directory.Exists(createdProfileDir));
            Assert.StartsWith(Path.GetFullPath(tempRoot), createdProfileDir, StringComparison.OrdinalIgnoreCase);

            // 模拟浏览器在临时 Profile 中写入缓存文件
            await File.WriteAllTextAsync(Path.Combine(createdProfileDir, "Preferences"), "{}");
            Assert.Contains("--remote-debugging-pipe", session.Metadata.EffectiveArguments);
            Assert.Contains(session.Metadata.EffectiveArguments, a => a.Contains("CalculateNativeWinOcclusion"));
        }

        Assert.True(backend.ForceTerminatedCalled || backend.GracefulShutdownCalled);
        Assert.False(tracker.IsManagedProcess(backend.AssignedPid));
        Assert.False(Directory.Exists(createdProfileDir));

        if (Directory.Exists(tempRoot))
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task LaunchAsync_FallsBackToLoopback127001EphemeralPortWhenPipeFails()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"pw-fallback-test-{Guid.NewGuid():N}");
        var tracker = new ManagedBrowserTracker();
        var backend = new FakeChromiumProcessBackend(failPipe: true);
        var launcher = new ManagedChromiumLauncher(backend, tracker);

        string createdProfileDir;
        await using (ManagedChromiumSession session = await launcher.LaunchAsync(new ChromiumLaunchOptions
        {
            ExecutablePath = @"C:\Mock\chrome.exe",
            ProfileRootDirectory = tempRoot,
            PreferPipe = true,
            FallbackToLoopbackPort = true
        }))
        {
            Assert.Equal(1, backend.PipeAttemptCount);
            Assert.Equal(1, backend.PortAttemptCount);
            Assert.True(session.Metadata.MayAffectForeground);
            Assert.False(session.Metadata.CountsAgainstZeroIntrusion);
            Assert.Equal(CdpTransportMode.WebSocket, session.Metadata.TransportMode);
            Assert.InRange(session.Metadata.LoopbackPort!.Value, 1, 65535);
            Assert.Equal("127.0.0.1", session.Metadata.LoopbackDebuggerUri!.Host);
            Assert.Contains($"--remote-debugging-port={session.Metadata.LoopbackPort}", session.Metadata.EffectiveArguments);
            Assert.Contains("--remote-debugging-address=127.0.0.1", session.Metadata.EffectiveArguments);
            createdProfileDir = session.Metadata.ProfileDirectory;
            Assert.True(Directory.Exists(createdProfileDir));
        }

        Assert.False(Directory.Exists(createdProfileDir));
        if (Directory.Exists(tempRoot))
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task LaunchAsync_RollsBackProfileDirectoryWhenAllTransportsFail()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"pw-fail-test-{Guid.NewGuid():N}");
        var backend = new FakeChromiumProcessBackend(failPipe: true, failPort: true);
        var launcher = new ManagedChromiumLauncher(backend);

        await Assert.ThrowsAsync<InvalidOperationException>(() => launcher.LaunchAsync(new ChromiumLaunchOptions
        {
            ExecutablePath = @"C:\Mock\msedge.exe",
            ProfileRootDirectory = tempRoot,
            PreferPipe = true,
            FallbackToLoopbackPort = true
        }));

        if (Directory.Exists(tempRoot))
        {
            Assert.Empty(Directory.GetDirectories(tempRoot));
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void Win32PipeReserved2LayoutAndKillOnCloseJobObject_AreValid()
    {
        using var writePipe = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        using var readPipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);

        byte[] crtTable = Win32ChromiumProcessBackend.BuildChromiumPipeReserved2(
            writePipe.ClientSafePipeHandle,
            readPipe.ClientSafePipeHandle);

        int fdCount = BinaryPrimitives.ReadInt32LittleEndian(crtTable.AsSpan(0, 4));
        Assert.Equal(5, fdCount);
        Assert.Equal((byte)0, crtTable[4]);
        Assert.Equal((byte)0, crtTable[5]);
        Assert.Equal((byte)0, crtTable[6]);
        Assert.Equal((byte)0x09, crtTable[7]);
        Assert.Equal((byte)0x09, crtTable[8]);

        int handlesOffset = 9;
        long h3 = BinaryPrimitives.ReadInt64LittleEndian(crtTable.AsSpan(handlesOffset + (3 * 8), 8));
        long h4 = BinaryPrimitives.ReadInt64LittleEndian(crtTable.AsSpan(handlesOffset + (4 * 8), 8));
        Assert.Equal(writePipe.ClientSafePipeHandle.DangerousGetHandle().ToInt64(), h3);
        Assert.Equal(readPipe.ClientSafePipeHandle.DangerousGetHandle().ToInt64(), h4);

        using var job = Win32ChromiumProcessBackend.CreateKillOnCloseJobGuard();
        Assert.True(job.IsValid);
    }

    [Fact]
    public async Task LaunchOptions_DefaultDisablesLoopbackFallback_AndSkipsPortAttemptWhenPipeFails()
    {
        var defaultOpts = new ChromiumLaunchOptions { ExecutablePath = @"C:\Mock\msedge.exe" };
        Assert.False(defaultOpts.FallbackToLoopbackPort);

        string tempRoot = Path.Combine(Path.GetTempPath(), $"pw-no-fallback-{Guid.NewGuid():N}");
        var backend = new FakeChromiumProcessBackend(failPipe: true, failPort: false);
        var launcher = new ManagedChromiumLauncher(backend);

        await Assert.ThrowsAsync<InvalidOperationException>(() => launcher.LaunchAsync(new ChromiumLaunchOptions
        {
            ExecutablePath = @"C:\Mock\msedge.exe",
            ProfileRootDirectory = tempRoot,
            PreferPipe = true
        }));

        Assert.Equal(1, backend.PipeAttemptCount);
        Assert.Equal(0, backend.PortAttemptCount);

        if (Directory.Exists(tempRoot))
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ExecutableTrustValidator_And_LoopbackTcpOwnerVerification_EnforceStrongBinding()
    {
        string tempFakeDir = Path.Combine(Path.GetTempPath(), $"pw-fake-chrome-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempFakeDir);
        try
        {
            string fakeChrome = Path.Combine(tempFakeDir, "chrome.exe");
            File.WriteAllText(fakeChrome, "not-a-signed-pe");

            ExecutableTrustDecision tempDenied = ExecutableTrustValidator.ValidateManagedBrowserExecutable(
                fakeChrome,
                requireStandardInstallLocation: false);
            Assert.False(tempDenied.IsTrusted);

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int boundPort = ((IPEndPoint)listener.LocalEndpoint).Port;

            Assert.True(LoopbackTcpOwnershipVerifier.VerifyLoopbackTcpListenerOwnedByProcessTree(
                boundPort,
                Environment.ProcessId,
                out int? ownerPid));
            Assert.Equal(Environment.ProcessId, ownerPid);

            // Round-4 P1-04: 连接级 TCP 四元组归属校验（真实已建连 ESTAB 回环连接属主校验，覆盖双栈 IPv4-mapped 与纯 IPv4 端点）
            using (var dualModeClient = new TcpClient())
            {
                dualModeClient.Connect(IPAddress.Loopback, boundPort);
                using TcpClient acceptedDual = listener.AcceptTcpClient();
                var clientLocalEp = (IPEndPoint)dualModeClient.Client.LocalEndPoint!;
                var serverEp = (IPEndPoint)dualModeClient.Client.RemoteEndPoint!;
                Assert.True(LoopbackTcpOwnershipVerifier.VerifyConnectedLoopbackConnectionOwnedByProcessTree(
                    clientLocalEp,
                    serverEp,
                    Environment.ProcessId,
                    Environment.ProcessId));
            }

            using (var probeClient = new TcpClient(AddressFamily.InterNetwork))
            {
                probeClient.Connect(IPAddress.Loopback, boundPort);
                using TcpClient accepted = listener.AcceptTcpClient();
                var clientLocalEp = (IPEndPoint)probeClient.Client.LocalEndPoint!;
                var serverEp = (IPEndPoint)probeClient.Client.RemoteEndPoint!;
                Assert.True(LoopbackTcpOwnershipVerifier.VerifyConnectedLoopbackConnectionOwnedByProcessTree(
                    clientLocalEp,
                    serverEp,
                    Environment.ProcessId,
                    Environment.ProcessId));
                Assert.False(LoopbackTcpOwnershipVerifier.VerifyConnectedLoopbackConnectionOwnedByProcessTree(
                    clientLocalEp,
                    serverEp,
                    rootPid: Environment.ProcessId + 99991,
                    expectedOwnerPid: Environment.ProcessId));
            }

            Assert.False(LoopbackTcpOwnershipVerifier.VerifyLoopbackTcpListenerOwnedByProcessTree(
                boundPort,
                rootPid: Environment.ProcessId + 99991,
                out _));

            // Round-3 P1-02: 通配监听 0.0.0.0（IPAddress.Any）必须标为冲突并拒绝归属放行
            using var anyListener = new TcpListener(IPAddress.Any, 0);
            anyListener.Start();
            int anyPort = ((IPEndPoint)anyListener.LocalEndpoint).Port;
            Assert.False(LoopbackTcpOwnershipVerifier.VerifyLoopbackTcpListenerOwnedByProcessTree(
                anyPort,
                Environment.ProcessId,
                out _,
                out _,
                out bool anyConflict));
            Assert.True(anyConflict);

            // Round-3 P1-02: IPv6 [::1] 回环监听归属校验通过且异进程拒绝
            try
            {
                using var v6Listener = new TcpListener(IPAddress.IPv6Loopback, 0);
                v6Listener.Start();
                int v6Port = ((IPEndPoint)v6Listener.LocalEndpoint).Port;

                Assert.True(LoopbackTcpOwnershipVerifier.VerifyLoopbackTcpListenerOwnedByProcessTree(
                    v6Port,
                    Environment.ProcessId,
                    out IPAddress? v6Address,
                    out int? v6OwnerPid,
                    out bool v6Conflict));
                Assert.Equal(IPAddress.IPv6Loopback, v6Address);
                Assert.Equal(Environment.ProcessId, v6OwnerPid);
                Assert.False(v6Conflict);

                Assert.False(LoopbackTcpOwnershipVerifier.VerifyLoopbackTcpListenerOwnedByProcessTree(
                    v6Port,
                    rootPid: Environment.ProcessId + 99991,
                    out _,
                    out _,
                    out bool v6WrongPidConflict));
                Assert.True(v6WrongPidConflict);
            }
            catch (SocketException)
            {
                // 若当前主机协议栈未启用 IPv6 回环则跳过 IPv6 段校验
            }
        }
        finally
        {
            if (Directory.Exists(tempFakeDir))
            {
                Directory.Delete(tempFakeDir, recursive: true);
            }
        }
    }

    private sealed class FakeChromiumProcessBackend(bool failPipe, bool failPort = false) : IChromiumProcessBackend
    {
        public int PipeAttemptCount { get; private set; }
        public int PortAttemptCount { get; private set; }
        public int AssignedPid { get; } = 42420;
        public bool GracefulShutdownCalled { get; private set; }
        public bool ForceTerminatedCalled { get; private set; }

        public Task<LaunchedProcessHandle> StartWithPipeAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            CancellationToken ct)
        {
            PipeAttemptCount++;
            if (failPipe)
            {
                throw new InvalidOperationException("Simulated pipe startup failure");
            }

            return Task.FromResult(CreateMockHandle(loopbackUri: null));
        }

        public Task<LaunchedProcessHandle> StartWithLoopbackPortAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            int loopbackPort,
            TimeSpan handshakeTimeout,
            CancellationToken ct)
        {
            PortAttemptCount++;
            if (failPort)
            {
                throw new InvalidOperationException("Simulated port startup failure");
            }

            return Task.FromResult(CreateMockHandle(new Uri($"ws://127.0.0.1:{loopbackPort}/devtools/browser/mock")));
        }

        private LaunchedProcessHandle CreateMockHandle(Uri? loopbackUri)
        {
            var s1 = new MemoryStream();
            var s2 = new MemoryStream();
            var client = CdpPipeClient.FromPipeStreams(s1, s2);
            return new LaunchedProcessHandle(
                AssignedPid,
                client,
                loopbackUri,
                gracefulStopAsync: _ =>
                {
                    GracefulShutdownCalled = true;
                    return Task.CompletedTask;
                },
                forceTerminate: () => ForceTerminatedCalled = true);
        }
    }
}
