using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using PhantomWin.Adapters.Chromium.Cdp;
using PhantomWin.Contracts.Errors;
using PhantomWin.Core.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Diagnostics.ToolHelp;
using Windows.Win32.System.JobObjects;
using Windows.Win32.System.Threading;

namespace PhantomWin.Adapters.Chromium.Launch;

/// <summary>可观测的受控进程与通道启动后端抽象（支持测试替身注入，避免 Wave 1 启动真实浏览器窗口）。</summary>
public interface IChromiumProcessBackend
{
    bool SupportsDynamicZeroPort => false;

    Task<LaunchedProcessHandle> StartWithPipeAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        CancellationToken ct);

    Task<LaunchedProcessHandle> StartWithPipeAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string? expectedPhysicalExecutablePath,
        string? expectedSha256,
        bool requireStandardInstallLocation,
        CancellationToken ct) =>
        StartWithPipeAsync(executablePath, arguments, ct);

    Task<LaunchedProcessHandle> StartWithLoopbackPortAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        int loopbackPort,
        TimeSpan handshakeTimeout,
        CancellationToken ct);

    Task<LaunchedProcessHandle> StartWithLoopbackPortAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        int loopbackPort,
        TimeSpan handshakeTimeout,
        string? expectedPhysicalExecutablePath,
        string? expectedSha256,
        bool requireStandardInstallLocation,
        CancellationToken ct) =>
        StartWithLoopbackPortAsync(executablePath, arguments, loopbackPort, handshakeTimeout, ct);
}

/// <summary>已启动浏览器进程与通道句柄封装。</summary>
public sealed class LaunchedProcessHandle : IAsyncDisposable
{
    private readonly Func<CancellationToken, Task>? _gracefulStopAsync;
    private readonly Action? _forceTerminate;
    private readonly Func<bool>? _confirmForceTerminate;
    private readonly Func<ValueTask>? _disposeResourcesAsync;
    private int _disposed;

    public LaunchedProcessHandle(
        int processId,
        CdpPipeClient client,
        Uri? loopbackDebuggerUri,
        Func<CancellationToken, Task>? gracefulStopAsync = null,
        Action? forceTerminate = null,
        Func<ValueTask>? disposeResourcesAsync = null,
        Func<bool>? hasExitedProbe = null,
        Func<bool>? confirmForceTerminate = null)
    {
        ProcessId = processId;
        Client = client ?? throw new ArgumentNullException(nameof(client));
        LoopbackDebuggerUri = loopbackDebuggerUri;
        _gracefulStopAsync = gracefulStopAsync;
        _forceTerminate = forceTerminate;
        _disposeResourcesAsync = disposeResourcesAsync;
        _hasExitedProbe = hasExitedProbe;
        _confirmForceTerminate = confirmForceTerminate;
    }

    private readonly Func<bool>? _hasExitedProbe;

    public int ProcessId { get; }

    public CdpPipeClient Client { get; }

    public Uri? LoopbackDebuggerUri { get; }

    public bool HasExited => _hasExitedProbe?.Invoke() ?? Volatile.Read(ref _disposed) != 0;

    /// <summary>释放会话时是否已明确观测或等待确认底层进程完全退出。</summary>
    public bool ExitConfirmed { get; private set; }

    public async Task ShutdownAsync(TimeSpan gracefulTimeout, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_gracefulStopAsync is not null)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(gracefulTimeout);
                await _gracefulStopAsync(cts.Token).ConfigureAwait(false);
            }
            catch
            {
                if (_confirmForceTerminate is not null)
                {
                    _ = _confirmForceTerminate();
                }
                else
                {
                    _forceTerminate?.Invoke();
                }
            }
        }
        else if (_confirmForceTerminate is not null)
        {
            _ = _confirmForceTerminate();
        }
        else
        {
            _forceTerminate?.Invoke();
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
            await Client.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        bool exited = false;
        if (_hasExitedProbe is not null)
        {
            try
            {
                exited = _hasExitedProbe();
            }
            catch
            {
                exited = false;
            }
        }

        if (!exited)
        {
            if (_confirmForceTerminate is not null)
            {
                try
                {
                    exited = _confirmForceTerminate();
                }
                catch
                {
                    exited = false;
                }
            }
            else
            {
                try
                {
                    _forceTerminate?.Invoke();
                }
                catch
                {
                }

                try
                {
                    exited = _hasExitedProbe?.Invoke() ?? true;
                }
                catch
                {
                    exited = false;
                }
            }
        }

        ExitConfirmed = exited;

        if (_disposeResourcesAsync is not null)
        {
            try
            {
                await _disposeResourcesAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }
}

/// <summary>
/// Win32 原生 Chromium 启动后端：
/// 1. 使用 <c>KILL_ON_JOB_CLOSE</c> Job Object 绑定整棵多进程树，杜绝孤儿进程；
/// 2. 在 <c>--remote-debugging-pipe</c> 模式下通过 <c>STARTUPINFOW.lpReserved2</c> 注入 CRT fd 3/4 匿名管道句柄，
///    先 <c>CREATE_SUSPENDED</c> 挂起入组后再 <c>ResumeThread</c>；
/// 3. 回退模式监听 <c>127.0.0.1</c> 指定空闲端口并拉取 <c>/json/version</c> 建立回环 WebSocket。
/// </summary>
public sealed partial class Win32ChromiumProcessBackend : IChromiumProcessBackend
{
    private const uint ProcThreadAttributeHandleList = 0x00020002u;

    public bool SupportsDynamicZeroPort => true;

    public Task<LaunchedProcessHandle> StartWithPipeAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        CancellationToken ct) =>
        StartWithPipeAsync(
            executablePath,
            arguments,
            expectedPhysicalExecutablePath: null,
            expectedSha256: null,
            requireStandardInstallLocation: false,
            ct);

    public async Task<LaunchedProcessHandle> StartWithPipeAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string? expectedPhysicalExecutablePath,
        string? expectedSha256,
        bool requireStandardInstallLocation,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        ExecutableTrustDecision trust = ExecutableTrustValidator.ValidateAndPinManagedBrowserExecutable(
            executablePath,
            requireStandardInstallLocation: requireStandardInstallLocation,
            out SafeFileHandle? pinnedExeHandle);
        if (!trust.IsTrusted || pinnedExeHandle is null)
        {
            pinnedExeHandle?.Dispose();
            throw new CdpException(ErrorCode.ERR_NOT_AUTHORIZED, trust.Reason);
        }

        if (!string.IsNullOrWhiteSpace(expectedPhysicalExecutablePath) &&
            !string.Equals(trust.NormalizedPath, Path.GetFullPath(expectedPhysicalExecutablePath.Trim()), StringComparison.OrdinalIgnoreCase))
        {
            pinnedExeHandle.Dispose();
            throw new CdpException(
                ErrorCode.ERR_NOT_AUTHORIZED,
                "托管浏览器物理可执行路径与 Host 已批准的文件身份不一致，按 fail-closed 拒绝启动。");
        }

        if (!string.IsNullOrWhiteSpace(expectedSha256) &&
            !string.Equals(trust.FileSha256, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            pinnedExeHandle.Dispose();
            throw new CdpException(
                ErrorCode.ERR_NOT_AUTHORIZED,
                "托管浏览器物理文件 SHA-256 摘要与 Host 预审身份不一致，按 fail-closed 拒绝启动。");
        }

        executablePath = trust.NormalizedPath;
        string? requiredSha256 = !string.IsNullOrWhiteSpace(expectedSha256) ? expectedSha256.Trim() : trust.FileSha256;

        AnonymousPipeServerStream? parentWrite = null;
        AnonymousPipeServerStream? parentRead = null;
        HANDLE jobHandle = default;
        Process? process = null;
        CdpPipeClient? client = null;

        try
        {
            using (pinnedExeHandle)
            {
                parentWrite = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
                parentRead = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);

                byte[] crtFdTable = BuildChromiumPipeReserved2(
                    parentWrite.ClientSafePipeHandle,
                    parentRead.ClientSafePipeHandle);

                nint[] inheritedPipeHandles =
                [
                    parentWrite.ClientSafePipeHandle.DangerousGetHandle(),
                    parentRead.ClientSafePipeHandle.DangerousGetHandle()
                ];

                (HANDLE createdJob, int pid, Process startedProcess) = StartProcessSuspendedIntoJob(
                    executablePath,
                    arguments,
                    crtFdTable,
                    inheritedPipeHandles,
                    requiredSha256);

                GC.KeepAlive(parentWrite);
                GC.KeepAlive(parentRead);

                jobHandle = createdJob;
                process = startedProcess;
            }

            parentWrite.DisposeLocalCopyOfClientHandle();
            parentRead.DisposeLocalCopyOfClientHandle();

            client = CdpPipeClient.FromPipeStreams(parentRead, parentWrite, leaveOpen: false);
            parentWrite = null;
            parentRead = null;

            // 发送 Browser.getVersion 验证匿名管道全双工握手成功
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(5));
            _ = await client.SendCommandAsync("Browser.getVersion", ct: probeCts.Token).ConfigureAwait(false);

            return WrapWin32Handle(process, jobHandle, client, loopbackUri: null);
        }
        catch
        {
            if (client is not null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }

            parentWrite?.Dispose();
            parentRead?.Dispose();
            TerminateAndCleanupWin32(process, jobHandle);
            throw;
        }
    }

    public Task<LaunchedProcessHandle> StartWithLoopbackPortAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        int loopbackPort,
        TimeSpan handshakeTimeout,
        CancellationToken ct) =>
        StartWithLoopbackPortAsync(
            executablePath,
            arguments,
            loopbackPort,
            handshakeTimeout,
            expectedPhysicalExecutablePath: null,
            expectedSha256: null,
            requireStandardInstallLocation: false,
            ct);

    public async Task<LaunchedProcessHandle> StartWithLoopbackPortAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        int loopbackPort,
        TimeSpan handshakeTimeout,
        string? expectedPhysicalExecutablePath,
        string? expectedSha256,
        bool requireStandardInstallLocation,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        ExecutableTrustDecision trust = ExecutableTrustValidator.ValidateAndPinManagedBrowserExecutable(
            executablePath,
            requireStandardInstallLocation: requireStandardInstallLocation,
            out SafeFileHandle? pinnedExeHandle);
        if (!trust.IsTrusted || pinnedExeHandle is null)
        {
            pinnedExeHandle?.Dispose();
            throw new CdpException(ErrorCode.ERR_NOT_AUTHORIZED, trust.Reason);
        }

        if (!string.IsNullOrWhiteSpace(expectedPhysicalExecutablePath) &&
            !string.Equals(trust.NormalizedPath, Path.GetFullPath(expectedPhysicalExecutablePath.Trim()), StringComparison.OrdinalIgnoreCase))
        {
            pinnedExeHandle.Dispose();
            throw new CdpException(
                ErrorCode.ERR_NOT_AUTHORIZED,
                "托管浏览器物理可执行路径与 Host 已批准的文件身份不一致，按 fail-closed 拒绝启动。");
        }

        if (!string.IsNullOrWhiteSpace(expectedSha256) &&
            !string.Equals(trust.FileSha256, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            pinnedExeHandle.Dispose();
            throw new CdpException(
                ErrorCode.ERR_NOT_AUTHORIZED,
                "托管浏览器物理文件 SHA-256 摘要与 Host 预审身份不一致，按 fail-closed 拒绝启动。");
        }

        executablePath = trust.NormalizedPath;
        string? requiredSha256 = !string.IsNullOrWhiteSpace(expectedSha256) ? expectedSha256.Trim() : trust.FileSha256;
        string? profileDir = ExtractUserDataDirectory(arguments);
        if (string.IsNullOrWhiteSpace(profileDir))
        {
            pinnedExeHandle.Dispose();
            throw new CdpException(ErrorCode.ERR_NOT_AUTHORIZED, "回环端口调试模式必须绑定隔离的 --user-data-dir 路径以校验 DevToolsActivePort。");
        }

        HANDLE jobHandle = default;
        Process? process = null;
        CdpPipeClient? client = null;

        try
        {
            using (pinnedExeHandle)
            {
                (HANDLE createdJob, _, Process startedProcess) = StartProcessSuspendedIntoJob(
                    executablePath,
                    arguments,
                    crtReserved2: null,
                    inheritedHandles: null,
                    requiredSha256);

                jobHandle = createdJob;
                process = startedProcess;
            }

            long rootStartTicks = WindowIdentityResolver.GetProcessStartTimeUtcTicks(process.Id);
            (Uri wsUri, IPAddress verifiedAddress, int verifiedPort, int verifiedOwnerPid) = await DiscoverLoopbackWebSocketUriAsync(
                loopbackPort,
                profileDir,
                process,
                jobHandle,
                rootStartTicks,
                handshakeTimeout,
                ct).ConfigureAwait(false);

            if (process.HasExited)
            {
                throw new CdpException(ErrorCode.ERR_INTERNAL, "受管浏览器进程在 WebSocket 握手前已退出。");
            }

            if (!VerifyLoopbackTcpListenerOwnedByProcessTree(
                    verifiedPort,
                    process.Id,
                    jobHandle,
                    rootStartTicks,
                    out IPAddress? reverifiedAddress,
                    out int? reverifiedOwnerPid,
                    out bool conflict) ||
                conflict ||
                reverifiedAddress is null ||
                !reverifiedAddress.Equals(verifiedAddress) ||
                reverifiedOwnerPid != verifiedOwnerPid)
            {
                throw new CdpException(
                    ErrorCode.ERR_NOT_AUTHORIZED,
                    "连接回环 WebSocket 前二次核验失败：端口不再专属于本次受管浏览器进程树或地址族/属主不一致。");
            }

            bool tcpEndpointVerified = false;
            client = await CdpPipeClient.ConnectWebSocketAsync(
                wsUri,
                handshakeTimeout,
                CdpPipeClient.DefaultMaxMessageBytes,
                ep =>
                {
                    bool ok = ep.Remote.Address.Equals(verifiedAddress) &&
                              ep.Remote.Port == verifiedPort &&
                              !process.HasExited &&
                              VerifyConnectedLoopbackConnectionOwnedByProcessTree(
                                  ep.Local,
                                  ep.Remote,
                                  process.Id,
                                  jobHandle,
                                  rootStartTicks,
                                  verifiedOwnerPid);
                    tcpEndpointVerified = ok;
                    return ok;
                },
                ct).ConfigureAwait(false);

            if (!tcpEndpointVerified || process.HasExited)
            {
                throw new CdpException(
                    ErrorCode.ERR_NOT_AUTHORIZED,
                    "WebSocket TCP 四元组进程树归属校验失败，拒绝连接到非目标进程树端口。");
            }

            return WrapWin32Handle(process, jobHandle, client, wsUri);
        }
        catch
        {
            if (client is not null)
            {
                await client.DisposeAsync().ConfigureAwait(false);
            }

            TerminateAndCleanupWin32(process, jobHandle);
            throw;
        }
    }

    /// <summary>
    /// 构建 MSVC CRT <c>STARTUPINFOW.lpReserved2</c> 文件描述符表（fd 0..2 空，fd 3 为浏览器读端，fd 4 为浏览器写端）。
    /// </summary>
    internal static byte[] BuildChromiumPipeReserved2(
        SafePipeHandle browserReadClientHandle,
        SafePipeHandle browserWriteClientHandle)
    {
        ArgumentNullException.ThrowIfNull(browserReadClientHandle);
        ArgumentNullException.ThrowIfNull(browserWriteClientHandle);

        const int fdCount = 5;
        const byte fOpenAndPipe = 0x01 | 0x08; // FOPEN | FPIPE
        int handleSize = nint.Size;
        byte[] buffer = new byte[4 + fdCount + (fdCount * handleSize)];

        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(0, 4), fdCount);
        buffer[4 + 0] = 0;
        buffer[4 + 1] = 0;
        buffer[4 + 2] = 0;
        buffer[4 + 3] = fOpenAndPipe;
        buffer[4 + 4] = fOpenAndPipe;

        int handlesOffset = 4 + fdCount;
        WriteHandle(buffer.AsSpan(handlesOffset + (0 * handleSize), handleSize), (nint)(-1));
        WriteHandle(buffer.AsSpan(handlesOffset + (1 * handleSize), handleSize), (nint)(-1));
        WriteHandle(buffer.AsSpan(handlesOffset + (2 * handleSize), handleSize), (nint)(-1));
        WriteHandle(buffer.AsSpan(handlesOffset + (3 * handleSize), handleSize), browserReadClientHandle.DangerousGetHandle());
        WriteHandle(buffer.AsSpan(handlesOffset + (4 * handleSize), handleSize), browserWriteClientHandle.DangerousGetHandle());

        return buffer;

        static void WriteHandle(Span<byte> target, nint handleValue)
        {
            if (nint.Size == 8)
            {
                BinaryPrimitives.WriteInt64LittleEndian(target, handleValue);
            }
            else
            {
                BinaryPrimitives.WriteInt32LittleEndian(target, (int)handleValue);
            }
        }
    }

    internal static unsafe HANDLE CreateKillOnCloseJobObject()
    {
        HANDLE job = PInvoke.CreateJobObject(null, (PCWSTR)null);
        if (job.IsNull)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObjectW 失败。");
        }

        JOBOBJECT_EXTENDED_LIMIT_INFORMATION info = default;
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;

        BOOL ok = PInvoke.SetInformationJobObject(
            job,
            JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation,
            &info,
            (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();
            PInvoke.CloseHandle(job);
            throw new Win32Exception(err, "SetInformationJobObject(KILL_ON_JOB_CLOSE) 失败。");
        }

        return job;
    }

    internal static KillOnCloseJobGuard CreateKillOnCloseJobGuard() => new(CreateKillOnCloseJobObject());

    internal sealed class KillOnCloseJobGuard : IDisposable
    {
        private HANDLE _handle;

        internal KillOnCloseJobGuard(HANDLE handle)
        {
            _handle = handle;
        }

        public bool IsValid => !_handle.IsNull;

        public void Dispose()
        {
            if (!_handle.IsNull)
            {
                PInvoke.CloseHandle(_handle);
                _handle = default;
            }
        }
    }

    internal static string FormatCommandLine(string executablePath, IReadOnlyList<string> arguments)
    {
        var sb = new StringBuilder();
        AppendQuotedArg(sb, executablePath);
        foreach (string arg in arguments)
        {
            sb.Append(' ');
            AppendQuotedArg(sb, arg);
        }

        return sb.ToString();
    }

    private static void AppendQuotedArg(StringBuilder sb, string arg)
    {
        if (arg.Length > 0 && !arg.Any(c => char.IsWhiteSpace(c) || c == '"'))
        {
            sb.Append(arg);
            return;
        }

        sb.Append('"');
        int backslashes = 0;
        foreach (char c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', (backslashes * 2) + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }

                sb.Append(c);
            }
        }

        if (backslashes > 0)
        {
            sb.Append('\\', backslashes * 2);
        }

        sb.Append('"');
    }

    private static unsafe (HANDLE Job, int Pid, Process ManagedProcess) StartProcessSuspendedIntoJob(
        string executablePath,
        IReadOnlyList<string> arguments,
        byte[]? crtReserved2,
        nint[]? inheritedHandles,
        string? expectedSha256 = null)
    {
        HANDLE job = CreateKillOnCloseJobObject();
        string commandLine = FormatCommandLine(executablePath, arguments);
        Span<char> cmdSpan = (commandLine + '\0').ToCharArray();
        PROCESS_INFORMATION procInfo = default;
        nint attrBuffer = nint.Zero;
        bool attrInitialized = false;

        try
        {
            bool inheritHandles = inheritedHandles is { Length: > 0 };
            fixed (byte* pReserved = crtReserved2)
            fixed (nint* pInheritedHandles = inheritedHandles)
            {
                var baseStartupInfo = new STARTUPINFOW
                {
                    cb = (uint)Marshal.SizeOf<STARTUPINFOW>(),
                    cbReserved2 = crtReserved2 is null ? (ushort)0 : checked((ushort)crtReserved2.Length),
                    lpReserved2 = pReserved
                };

                PROCESS_CREATION_FLAGS creationFlags =
                    PROCESS_CREATION_FLAGS.CREATE_SUSPENDED |
                    PROCESS_CREATION_FLAGS.CREATE_UNICODE_ENVIRONMENT;

                BOOL created;
                if (inheritHandles)
                {
                    nuint attrListSize = 0;
                    _ = PInvoke.InitializeProcThreadAttributeList(LPPROC_THREAD_ATTRIBUTE_LIST.Null, 1, 0, &attrListSize);
                    if (attrListSize == 0)
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList 获取大小失败。");
                    }

                    attrBuffer = Marshal.AllocHGlobal(checked((int)attrListSize));
                    var attrList = new LPPROC_THREAD_ATTRIBUTE_LIST((void*)attrBuffer);
                    if (!PInvoke.InitializeProcThreadAttributeList(attrList, 1, 0, &attrListSize))
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList 初始化失败。");
                    }

                    attrInitialized = true;
                    if (!PInvoke.UpdateProcThreadAttribute(
                            attrList,
                            0,
                            (nuint)ProcThreadAttributeHandleList,
                            pInheritedHandles,
                            (nuint)(inheritedHandles!.Length * nint.Size),
                            null,
                            null))
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute(PROC_THREAD_ATTRIBUTE_HANDLE_LIST) 失败。");
                    }

                    baseStartupInfo.cb = (uint)Marshal.SizeOf<STARTUPINFOEXW>();
                    var startupEx = new STARTUPINFOEXW
                    {
                        StartupInfo = baseStartupInfo,
                        lpAttributeList = attrList
                    };

                    created = PInvoke.CreateProcess(
                        executablePath,
                        ref cmdSpan,
                        null,
                        null,
                        true,
                        creationFlags | PROCESS_CREATION_FLAGS.EXTENDED_STARTUPINFO_PRESENT,
                        null,
                        null,
                        in startupEx.StartupInfo,
                        out procInfo);
                }
                else
                {
                    created = PInvoke.CreateProcess(
                        executablePath,
                        ref cmdSpan,
                        null,
                        null,
                        false,
                        creationFlags,
                        null,
                        null,
                        in baseStartupInfo,
                        out procInfo);
                }

                if (!created)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateProcessW 启动失败: {Path.GetFileName(executablePath)}");
                }
            }

            if (!PInvoke.AssignProcessToJobObject(job, procInfo.hProcess))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "AssignProcessToJobObject 失败。");
            }

            int pid = checked((int)procInfo.dwProcessId);
            string? launchedImagePath = WindowIdentityResolver.GetProcessImagePath(pid);
            if (string.IsNullOrWhiteSpace(launchedImagePath) ||
                !ExecutableTrustValidator.TryResolvePhysicalPath(launchedImagePath, out string resolvedLaunchedImagePath, out _) ||
                !string.Equals(resolvedLaunchedImagePath, executablePath, StringComparison.OrdinalIgnoreCase))
            {
                throw new CdpException(
                    ErrorCode.ERR_NOT_AUTHORIZED,
                    "已创建挂起浏览器进程的实际主映像路径与已验签绑定目标不一致，恢复主线程前已终止。");
            }

            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                using FileStream imageFs = File.Open(resolvedLaunchedImagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                string actualSha256 = Convert.ToHexStringLower(SHA256.HashData(imageFs));
                if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new CdpException(
                        ErrorCode.ERR_NOT_AUTHORIZED,
                        "已创建挂起浏览器进程的实际主映像 SHA-256 与预审摘要不一致，恢复主线程前已终止。");
                }
            }

            if (PInvoke.ResumeThread(procInfo.hThread) == unchecked((uint)-1))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "ResumeThread 失败。");
            }

            Process process = Process.GetProcessById(pid);
            return (job, pid, process);
        }
        catch
        {
            if (!procInfo.hProcess.IsNull)
            {
                _ = PInvoke.TerminateProcess(procInfo.hProcess, 1);
                PInvoke.TerminateJobObject(job, 1);
            }

            PInvoke.CloseHandle(job);
            throw;
        }
        finally
        {
            if (attrInitialized && attrBuffer != nint.Zero)
            {
                PInvoke.DeleteProcThreadAttributeList(new LPPROC_THREAD_ATTRIBUTE_LIST((void*)attrBuffer));
            }

            if (attrBuffer != nint.Zero)
            {
                Marshal.FreeHGlobal(attrBuffer);
            }

            if (!procInfo.hThread.IsNull)
            {
                PInvoke.CloseHandle(procInfo.hThread);
            }

            if (!procInfo.hProcess.IsNull)
            {
                PInvoke.CloseHandle(procInfo.hProcess);
            }
        }
    }

    private static string? ExtractUserDataDirectory(IReadOnlyList<string> arguments)
    {
        const string prefix = "--user-data-dir=";
        foreach (string arg in arguments)
        {
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return arg[prefix.Length..].Trim();
            }
        }

        return null;
    }

    private static async Task<(Uri WsUri, IPAddress VerifiedAddress, int VerifiedPort, int VerifiedOwnerPid)> DiscoverLoopbackWebSocketUriAsync(
        int requestedPort,
        string profileDir,
        Process process,
        HANDLE jobHandle,
        long rootStartTicks,
        TimeSpan timeout,
        CancellationToken ct)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;

        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();

            if (process.HasExited)
            {
                throw new CdpException(
                    ErrorCode.ERR_INTERNAL,
                    $"Chromium 进程在暴露调试端点前已退出 (exitCode={process.ExitCode})。");
            }

            int actualPort = requestedPort;
            string? expectedWsPath = null;
            string activePortPath = Path.Combine(profileDir, "DevToolsActivePort");
            if (File.Exists(activePortPath))
            {
                try
                {
                    string[] lines = await File.ReadAllLinesAsync(activePortPath, ct).ConfigureAwait(false);
                    if (lines.Length >= 2 &&
                        int.TryParse(lines[0].Trim(), out int parsedPort) &&
                        parsedPort is > 0 and <= 65535 &&
                        lines[1].Trim().StartsWith("/devtools/", StringComparison.Ordinal))
                    {
                        if (requestedPort > 0 && parsedPort != requestedPort)
                        {
                            throw new CdpException(
                                ErrorCode.ERR_NOT_AUTHORIZED,
                                "DevToolsActivePort 端口与预期监听端口不一致，拒绝连接。");
                        }

                        actualPort = parsedPort;
                        expectedWsPath = lines[1].Trim();
                    }
                }
                catch (CdpException)
                {
                    throw;
                }
                catch
                {
                }
            }

            if (actualPort > 0 && !string.IsNullOrWhiteSpace(expectedWsPath))
            {
                if (!VerifyLoopbackTcpListenerOwnedByProcessTree(
                        actualPort,
                        process.Id,
                        jobHandle,
                        rootStartTicks,
                        out IPAddress? verifiedIp,
                        out int? ownerPid,
                        out bool ambiguousConflict))
                {
                    if (ambiguousConflict || ownerPid.HasValue)
                    {
                        throw new CdpException(
                            ErrorCode.ERR_NOT_AUTHORIZED,
                            "本地回环调试端口存在非本次托管浏览器进程树监听器或通配/多进程监听冲突，拒绝回环 CDP 绑定。");
                    }
                }
                else if (verifiedIp is not null && ownerPid is { } verifiedPid)
                {
                    try
                    {
                        using var handler = new SocketsHttpHandler
                        {
                            AllowAutoRedirect = false,
                            UseProxy = false,
                            ConnectCallback = async (context, token) =>
                            {
                                if (!IPAddress.TryParse(context.DnsEndPoint.Host.Trim('[', ']'), out IPAddress? targetIp) ||
                                    !targetIp.Equals(verifiedIp) ||
                                    context.DnsEndPoint.Port != actualPort)
                                {
                                    throw new CdpException(
                                        ErrorCode.ERR_NOT_AUTHORIZED,
                                        "/json/version 连接端点与已校验回环监听器不一致。");
                                }

                                var tcpSocket = new Socket(targetIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                                {
                                    NoDelay = true
                                };
                                try
                                {
                                    await tcpSocket.ConnectAsync(new IPEndPoint(targetIp, actualPort), token).ConfigureAwait(false);
                                    if (tcpSocket.LocalEndPoint is not IPEndPoint localEp ||
                                        tcpSocket.RemoteEndPoint is not IPEndPoint remoteEp ||
                                        process.HasExited ||
                                        !VerifyConnectedLoopbackConnectionOwnedByProcessTree(
                                            localEp,
                                            remoteEp,
                                            process.Id,
                                            jobHandle,
                                            rootStartTicks,
                                            verifiedPid))
                                    {
                                        throw new CdpException(
                                            ErrorCode.ERR_NOT_AUTHORIZED,
                                            "/json/version HTTP TCP 连接四元组归属校验失败，拒绝在未验证对端发送请求。");
                                    }

                                    return new NetworkStream(tcpSocket, ownsSocket: true);
                                }
                                catch
                                {
                                    tcpSocket.Dispose();
                                    throw;
                                }
                            }
                        };
                        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(500) };

                        string hostLiteral = verifiedIp.AddressFamily == AddressFamily.InterNetworkV6
                            ? $"[{verifiedIp}]"
                            : verifiedIp.ToString();
                        var versionEndpoint = new Uri($"http://{hostLiteral}:{actualPort}/json/version");
                        using HttpResponseMessage response = await http.GetAsync(versionEndpoint, ct).ConfigureAwait(false);
                        if ((int)response.StatusCode is >= 300 and < 400)
                        {
                            throw new CdpException(
                                ErrorCode.ERR_NOT_AUTHORIZED,
                                "/json/version 返回了 HTTP 重定向响应，拒绝跟随重定向。");
                        }

                        if (response.IsSuccessStatusCode)
                        {
                            string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                            using JsonDocument doc = JsonDocument.Parse(json);
                            if (doc.RootElement.TryGetProperty("webSocketDebuggerUrl", out JsonElement wsElem) &&
                                wsElem.ValueKind == JsonValueKind.String &&
                                Uri.TryCreate(wsElem.GetString(), UriKind.Absolute, out Uri? wsUri))
                            {
                                CdpPipeClient.ValidateLoopbackWebSocketUri(wsUri);
                                if (!IPAddress.TryParse(wsUri.Host.Trim('[', ']'), out IPAddress? wsHostIp) ||
                                    !wsHostIp.Equals(verifiedIp))
                                {
                                    throw new CdpException(
                                        ErrorCode.ERR_NOT_AUTHORIZED,
                                        "/json/version 返回的回环主机地址与已验证监听器地址族/IP 不一致。");
                                }

                                if (wsUri.Port != actualPort)
                                {
                                    throw new CdpException(
                                        ErrorCode.ERR_NOT_AUTHORIZED,
                                        "/json/version 返回的端口与所属浏览器监听端口不一致。");
                                }

                                if (!string.Equals(wsUri.AbsolutePath, expectedWsPath, StringComparison.Ordinal))
                                {
                                    throw new CdpException(
                                        ErrorCode.ERR_NOT_AUTHORIZED,
                                        "/json/version WebSocket 路径与 DevToolsActivePort 不一致。");
                                }

                                return (wsUri, verifiedIp, actualPort, verifiedPid);
                            }
                        }
                    }
                    catch (CdpException)
                    {
                        throw;
                    }
                    catch
                    {
                    }
                }
            }

            await Task.Delay(50, ct).ConfigureAwait(false);
        }

        throw new CdpException(
            ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED,
            $"等待托管浏览器回环 CDP 端点就绪及进程归属校验超时 ({timeout.TotalMilliseconds:F0} ms)。");
    }

    internal static bool VerifyLoopbackTcpListenerOwnedByProcessTree(int port, int rootPid, out int? listenerOwnerPid) =>
        VerifyLoopbackTcpListenerOwnedByProcessTree(
            port,
            rootPid,
            HANDLE.Null,
            rootStartTimeUtcTicks: 0,
            out _,
            out listenerOwnerPid,
            out _);

    internal static bool VerifyLoopbackTcpListenerOwnedByProcessTree(
        int port,
        int rootPid,
        out IPAddress? verifiedLoopbackAddress,
        out int? listenerOwnerPid,
        out bool ambiguousOrAlienConflict) =>
        VerifyLoopbackTcpListenerOwnedByProcessTree(
            port,
            rootPid,
            HANDLE.Null,
            rootStartTimeUtcTicks: 0,
            out verifiedLoopbackAddress,
            out listenerOwnerPid,
            out ambiguousOrAlienConflict);

    internal static unsafe bool VerifyLoopbackTcpListenerOwnedByProcessTree(
        int port,
        int rootPid,
        HANDLE jobHandle,
        long rootStartTimeUtcTicks,
        out IPAddress? verifiedLoopbackAddress,
        out int? listenerOwnerPid,
        out bool ambiguousOrAlienConflict)
    {
        verifiedLoopbackAddress = null;
        listenerOwnerPid = null;
        ambiguousOrAlienConflict = false;

        if (port is <= 0 or > 65535 || rootPid <= 0)
        {
            return false;
        }

        HashSet<int> treePids = CollectProcessTreePids(rootPid, rootStartTimeUtcTicks);
        var validOwners = new List<(IPAddress Address, int OwnerPid)>();

        if (!InspectTcpListenerRowsV4(port, rootPid, jobHandle, treePids, validOwners, ref listenerOwnerPid, ref ambiguousOrAlienConflict))
        {
            return false;
        }

        if (!InspectTcpListenerRowsV6(port, rootPid, jobHandle, treePids, validOwners, ref listenerOwnerPid, ref ambiguousOrAlienConflict))
        {
            return false;
        }

        if (ambiguousOrAlienConflict || validOwners.Count == 0)
        {
            return false;
        }

        // 即使同属于本进程树，若出现多个不同 PID 分别监听该端口，同样视为歧义冲突并 fail-closed 拒绝。
        int uniqueOwnerPid = validOwners[0].OwnerPid;
        for (int i = 1; i < validOwners.Count; i++)
        {
            if (validOwners[i].OwnerPid != uniqueOwnerPid)
            {
                ambiguousOrAlienConflict = true;
                return false;
            }
        }

        // 若同一进程 PID 同时绑定 IPv4 与 IPv6（且无任何外域冲突），优先返回 127.0.0.1。
        (IPAddress Address, int OwnerPid) chosen = validOwners[0];
        foreach ((IPAddress Address, int OwnerPid) item in validOwners)
        {
            if (item.Address.Equals(IPAddress.Loopback))
            {
                chosen = item;
                break;
            }
        }

        verifiedLoopbackAddress = chosen.Address;
        listenerOwnerPid = chosen.OwnerPid;
        return true;
    }

    internal static bool VerifyConnectedLoopbackConnectionOwnedByProcessTree(
        IPEndPoint localClientEndPoint,
        IPEndPoint remoteServerEndPoint,
        int rootPid,
        int expectedOwnerPid) =>
        VerifyConnectedLoopbackConnectionOwnedByProcessTree(
            localClientEndPoint,
            remoteServerEndPoint,
            rootPid,
            HANDLE.Null,
            rootStartTimeUtcTicks: 0,
            expectedOwnerPid);

    internal static unsafe bool VerifyConnectedLoopbackConnectionOwnedByProcessTree(
        IPEndPoint localClientEndPoint,
        IPEndPoint remoteServerEndPoint,
        int rootPid,
        HANDLE jobHandle,
        long rootStartTimeUtcTicks,
        int expectedOwnerPid)
    {
        IPAddress localAddress = localClientEndPoint.Address.IsIPv4MappedToIPv6
            ? localClientEndPoint.Address.MapToIPv4()
            : localClientEndPoint.Address;
        IPAddress remoteAddress = remoteServerEndPoint.Address.IsIPv4MappedToIPv6
            ? remoteServerEndPoint.Address.MapToIPv4()
            : remoteServerEndPoint.Address;

        if (rootPid <= 0 || expectedOwnerPid <= 0 ||
            !IPAddress.IsLoopback(localAddress) ||
            !IPAddress.IsLoopback(remoteAddress) ||
            localAddress.AddressFamily != remoteAddress.AddressFamily)
        {
            return false;
        }

        HashSet<int> treePids = CollectProcessTreePids(rootPid, rootStartTimeUtcTicks);
        const int tcpTableOwnerPidConnections = 4;
        const uint mibTcpStateEstab = 5;
        uint af = remoteAddress.AddressFamily == AddressFamily.InterNetworkV6 ? 23u : 2u;

        if (!TryQueryExtendedTcpTable(af, tcpTableOwnerPidConnections, out byte[]? buffer) || buffer is null)
        {
            return false;
        }

        int count = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(0, 4));
        if (af == 2u)
        {
            int entrySize = sizeof(MIB_TCPROW_OWNER_PID);
            if (count <= 0 || 4L + ((long)count * entrySize) > buffer.Length)
            {
                return false;
            }

            fixed (byte* pBuf = buffer)
            {
                MIB_TCPROW_OWNER_PID* rows = (MIB_TCPROW_OWNER_PID*)(pBuf + 4);
                uint expectedServerAddr = BitConverter.ToUInt32(remoteAddress.GetAddressBytes(), 0);
                uint expectedClientAddr = BitConverter.ToUInt32(localAddress.GetAddressBytes(), 0);
                for (int i = 0; i < count; i++)
                {
                    if (rows[i].dwState != mibTcpStateEstab)
                    {
                        continue;
                    }

                    int rowLocalPort = DecodeNetworkPort(rows[i].dwLocalPort);
                    int rowRemotePort = DecodeNetworkPort(rows[i].dwRemotePort);
                    if (rows[i].dwLocalAddr == expectedServerAddr &&
                        rowLocalPort == remoteServerEndPoint.Port &&
                        rows[i].dwRemoteAddr == expectedClientAddr &&
                        rowRemotePort == localClientEndPoint.Port)
                    {
                        int owner = checked((int)rows[i].dwOwningPid);
                        return owner == expectedOwnerPid && IsPidVerifiedOwned(owner, rootPid, jobHandle, treePids);
                    }
                }
            }
        }
        else
        {
            int entrySize = sizeof(MIB_TCP6ROW_OWNER_PID);
            if (count <= 0 || 4L + ((long)count * entrySize) > buffer.Length)
            {
                return false;
            }

            fixed (byte* pBuf = buffer)
            {
                MIB_TCP6ROW_OWNER_PID* rows = (MIB_TCP6ROW_OWNER_PID*)(pBuf + 4);
                byte[] expectedServerBytes = remoteAddress.GetAddressBytes();
                byte[] expectedClientBytes = localAddress.GetAddressBytes();
                for (int i = 0; i < count; i++)
                {
                    if (rows[i].dwState != mibTcpStateEstab)
                    {
                        continue;
                    }

                    int rowLocalPort = DecodeNetworkPort(rows[i].dwLocalPort);
                    int rowRemotePort = DecodeNetworkPort(rows[i].dwRemotePort);
                    if (rowLocalPort == remoteServerEndPoint.Port &&
                        rowRemotePort == localClientEndPoint.Port &&
                        new ReadOnlySpan<byte>(rows[i].ucLocalAddr, 16).SequenceEqual(expectedServerBytes) &&
                        new ReadOnlySpan<byte>(rows[i].ucRemoteAddr, 16).SequenceEqual(expectedClientBytes))
                    {
                        int owner = checked((int)rows[i].dwOwningPid);
                        return owner == expectedOwnerPid && IsPidVerifiedOwned(owner, rootPid, jobHandle, treePids);
                    }
                }
            }
        }

        return false;
    }

    private static int DecodeNetworkPort(uint rawPort) =>
        (int)(((rawPort & 0xFF) << 8) | ((rawPort >> 8) & 0xFF));

    private static unsafe bool TryQueryExtendedTcpTable(uint addressFamily, int tableClass, out byte[]? buffer)
    {
        buffer = null;
        const uint errorInsufficientBuffer = 122;
        int bufferSize = 0;
        uint rc1 = GetExtendedTcpTable(nint.Zero, ref bufferSize, order: false, addressFamily, tableClass, 0);
        if ((rc1 != 0 && rc1 != errorInsufficientBuffer) || bufferSize < 4 || bufferSize > 8 * 1024 * 1024)
        {
            return false;
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            byte[] candidate = new byte[bufferSize];
            fixed (byte* pBuf = candidate)
            {
                uint rc2 = GetExtendedTcpTable((nint)pBuf, ref bufferSize, order: false, addressFamily, tableClass, 0);
                if (rc2 == 0)
                {
                    buffer = candidate;
                    return true;
                }

                if (rc2 != errorInsufficientBuffer || bufferSize < 4 || bufferSize > 8 * 1024 * 1024)
                {
                    return false;
                }
            }
        }

        return false;
    }

    private static unsafe bool InspectTcpListenerRowsV4(
        int port,
        int rootPid,
        HANDLE jobHandle,
        HashSet<int> treePids,
        List<(IPAddress Address, int OwnerPid)> validOwners,
        ref int? listenerOwnerPid,
        ref bool ambiguousOrAlienConflict)
    {
        const uint afInet = 2;
        const int tcpTableOwnerPidListener = 3;
        if (!TryQueryExtendedTcpTable(afInet, tcpTableOwnerPidListener, out byte[]? buffer) || buffer is null)
        {
            return false;
        }

        fixed (byte* pBuf = buffer)
        {
            int count = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(0, 4));
            int entrySize = sizeof(MIB_TCPROW_OWNER_PID);
            if (count < 0 || 4L + ((long)count * entrySize) > buffer.Length)
            {
                return false;
            }

            if (count == 0)
            {
                return true;
            }

            MIB_TCPROW_OWNER_PID* rows = (MIB_TCPROW_OWNER_PID*)(pBuf + 4);
            for (int i = 0; i < count; i++)
            {
                int rowPort = DecodeNetworkPort(rows[i].dwLocalPort);
                if (rowPort != port)
                {
                    continue;
                }

                uint localAddr = rows[i].dwLocalAddr;
                int owner = checked((int)rows[i].dwOwningPid);

                // 严格拒绝 0.0.0.0 通配或非 127.0.0.1 的同端口绑定（防止端口抢占与局域网暴露）
                if (localAddr != 0x0100007Fu)
                {
                    listenerOwnerPid ??= owner;
                    ambiguousOrAlienConflict = true;
                    return false;
                }

                if (!IsPidVerifiedOwned(owner, rootPid, jobHandle, treePids))
                {
                    listenerOwnerPid = owner;
                    ambiguousOrAlienConflict = true;
                    return false;
                }

                validOwners.Add((IPAddress.Loopback, owner));
            }
        }

        return true;
    }

    private static unsafe bool InspectTcpListenerRowsV6(
        int port,
        int rootPid,
        HANDLE jobHandle,
        HashSet<int> treePids,
        List<(IPAddress Address, int OwnerPid)> validOwners,
        ref int? listenerOwnerPid,
        ref bool ambiguousOrAlienConflict)
    {
        const uint afInet6 = 23;
        const int tcpTableOwnerPidListener = 3;
        if (!TryQueryExtendedTcpTable(afInet6, tcpTableOwnerPidListener, out byte[]? buffer) || buffer is null)
        {
            return false;
        }

        fixed (byte* pBuf = buffer)
        {
            int count = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(0, 4));
            int entrySize = sizeof(MIB_TCP6ROW_OWNER_PID);
            if (count < 0 || 4L + ((long)count * entrySize) > buffer.Length)
            {
                return false;
            }

            if (count == 0)
            {
                return true;
            }

            MIB_TCP6ROW_OWNER_PID* rows = (MIB_TCP6ROW_OWNER_PID*)(pBuf + 4);
            for (int i = 0; i < count; i++)
            {
                int rowPort = DecodeNetworkPort(rows[i].dwLocalPort);
                if (rowPort != port)
                {
                    continue;
                }

                var addr = new IPAddress(new ReadOnlySpan<byte>(rows[i].ucLocalAddr, 16));
                int owner = checked((int)rows[i].dwOwningPid);

                // 严格拒绝 [::] 通配或非 [::1] 监听器
                if (!addr.Equals(IPAddress.IPv6Loopback))
                {
                    listenerOwnerPid ??= owner;
                    ambiguousOrAlienConflict = true;
                    return false;
                }

                if (!IsPidVerifiedOwned(owner, rootPid, jobHandle, treePids))
                {
                    listenerOwnerPid = owner;
                    ambiguousOrAlienConflict = true;
                    return false;
                }

                validOwners.Add((IPAddress.IPv6Loopback, owner));
            }
        }

        return true;
    }

    private static bool IsPidVerifiedOwned(int ownerPid, int rootPid, HANDLE jobHandle, HashSet<int> treePids)
    {
        if (ownerPid <= 0 || !treePids.Contains(ownerPid))
        {
            return false;
        }

        if (jobHandle.IsNull)
        {
            return true;
        }

        const uint processQueryLimitedInformation = 0x1000;
        nint hProc = NativeOpenProcess(processQueryLimitedInformation, false, (uint)ownerPid);
        if (hProc == nint.Zero)
        {
            return false;
        }

        try
        {
            return NativeIsProcessInJob(hProc, (nint)jobHandle, out bool inJob) && inJob;
        }
        finally
        {
            _ = PInvoke.CloseHandle(new HANDLE(hProc));
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "OpenProcess", SetLastError = true)]
    private static partial nint NativeOpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle,
        uint dwProcessId);

    [LibraryImport("kernel32.dll", EntryPoint = "IsProcessInJob", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool NativeIsProcessInJob(
        nint processHandle,
        nint jobHandle,
        [MarshalAs(UnmanagedType.Bool)] out bool result);

    private static unsafe HashSet<int> CollectProcessTreePids(int rootPid, long rootStartTimeUtcTicks)
    {
        var tree = new HashSet<int>();
        if (rootStartTimeUtcTicks > 0)
        {
            long liveRootTicks = WindowIdentityResolver.GetProcessStartTimeUtcTicks(rootPid);
            if (liveRootTicks > 0 && liveRootTicks != rootStartTimeUtcTicks)
            {
                return tree;
            }
        }

        tree.Add(rootPid);
        var childrenByParent = new Dictionary<int, List<int>>();

        using var snapshot = PInvoke.CreateToolhelp32Snapshot_SafeHandle(
            CREATE_TOOLHELP_SNAPSHOT_FLAGS.TH32CS_SNAPPROCESS,
            0);
        if (snapshot.IsInvalid)
        {
            return tree;
        }

        var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
        if (PInvoke.Process32FirstW(snapshot, ref entry))
        {
            do
            {
                int pid = checked((int)entry.th32ProcessID);
                int parentPid = checked((int)entry.th32ParentProcessID);
                if (!childrenByParent.TryGetValue(parentPid, out List<int>? list))
                {
                    list = [];
                    childrenByParent[parentPid] = list;
                }

                list.Add(pid);
            }
            while (PInvoke.Process32NextW(snapshot, ref entry));
        }

        var queue = new Queue<int>();
        queue.Enqueue(rootPid);
        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            if (childrenByParent.TryGetValue(cur, out List<int>? children))
            {
                foreach (int child in children)
                {
                    if (rootStartTimeUtcTicks > 0)
                    {
                        long childTicks = WindowIdentityResolver.GetProcessStartTimeUtcTicks(child);
                        if (childTicks > 0 && childTicks < rootStartTimeUtcTicks)
                        {
                            continue;
                        }
                    }

                    if (tree.Add(child))
                    {
                        queue.Enqueue(child);
                    }
                }
            }
        }

        return tree;
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetExtendedTcpTable(
        nint pTcpTable,
        ref int pdwSize,
        [MarshalAs(UnmanagedType.Bool)] bool order,
        uint ulAf,
        int tableClass,
        uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint dwState;
        public uint dwLocalAddr;
        public uint dwLocalPort;
        public uint dwRemoteAddr;
        public uint dwRemotePort;
        public uint dwOwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct MIB_TCP6ROW_OWNER_PID
    {
        public fixed byte ucLocalAddr[16];
        public uint dwLocalScopeId;
        public uint dwLocalPort;
        public fixed byte ucRemoteAddr[16];
        public uint dwRemoteScopeId;
        public uint dwRemotePort;
        public uint dwState;
        public uint dwOwningPid;
    }

    private static LaunchedProcessHandle WrapWin32Handle(
        Process process,
        HANDLE jobHandle,
        CdpPipeClient client,
        Uri? loopbackUri)
    {
        return new LaunchedProcessHandle(
            process.Id,
            client,
            loopbackUri,
            gracefulStopAsync: async ct =>
            {
                try
                {
                    if (!client.IsClosed)
                    {
                        await client.SendCommandAsync("Browser.close", timeout: TimeSpan.FromMilliseconds(1500), ct: ct).ConfigureAwait(false);
                    }
                }
                catch
                {
                }

                if (!process.HasExited)
                {
                    await process.WaitForExitAsync(ct).ConfigureAwait(false);
                }
            },
            forceTerminate: () => _ = TerminateJobOnly(process, jobHandle),
            disposeResourcesAsync: () =>
            {
                if (!jobHandle.IsNull)
                {
                    PInvoke.CloseHandle(jobHandle);
                    jobHandle = default;
                }

                process.Dispose();
                return ValueTask.CompletedTask;
            },
            hasExitedProbe: () =>
            {
                try
                {
                    return process.HasExited;
                }
                catch
                {
                    return false;
                }
            },
            confirmForceTerminate: () => TerminateJobOnly(process, jobHandle));
    }

    private static bool TerminateJobOnly(Process? process, HANDLE jobHandle)
    {
        if (!jobHandle.IsNull)
        {
            _ = PInvoke.TerminateJobObject(jobHandle, 1);
        }

        if (process is null)
        {
            return true;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            return process.WaitForExit(2000);
        }
        catch
        {
            try
            {
                return process.HasExited;
            }
            catch
            {
                return false;
            }
        }
    }

    private static void TerminateAndCleanupWin32(Process? process, HANDLE jobHandle)
    {
        _ = TerminateJobOnly(process, jobHandle);
        if (!jobHandle.IsNull)
        {
            PInvoke.CloseHandle(jobHandle);
        }

        process?.Dispose();
    }
}
