using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using PhantomWin.Adapters.Chromium.Cdp;
using PhantomWin.Contracts.Errors;
using PhantomWin.Core.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.JobObjects;
using Windows.Win32.System.Threading;

namespace PhantomWin.Adapters.Chromium.Launch;

/// <summary>
/// Win32 原生 Chromium 启动后端：
/// 1. 使用 <c>KILL_ON_JOB_CLOSE</c> Job Object 绑定整棵多进程树，杜绝孤儿进程；
/// 2. 在 <c>--remote-debugging-pipe</c> 模式下通过 <c>STARTUPINFOW.lpReserved2</c> 注入 CRT fd 3/4 匿名管道句柄，
///    先 <c>CREATE_SUSPENDED</c> 挂起入组后再 <c>ResumeThread</c>；
/// 3. 回退模式监听 <c>127.0.0.1</c> 指定空闲端口并通过 <see cref="LoopbackTcpOwnershipVerifier"/> 校验属主后建立回环 WebSocket。
/// </summary>
public sealed class Win32ChromiumProcessBackend : IChromiumProcessBackend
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

        (SafeFileHandle pinnedExeHandle, string verifiedPath, string? requiredSha256) = ValidateAndPinBrowserExecutable(
            executablePath,
            expectedPhysicalExecutablePath,
            expectedSha256,
            requireStandardInstallLocation);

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

                (HANDLE createdJob, _, Process startedProcess) = StartProcessSuspendedIntoJob(
                    verifiedPath,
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

        string? profileDir = ExtractUserDataDirectory(arguments);
        if (string.IsNullOrWhiteSpace(profileDir))
        {
            throw new CdpException(ErrorCode.ERR_NOT_AUTHORIZED, "回环端口调试模式必须绑定隔离的 --user-data-dir 路径以校验 DevToolsActivePort。");
        }

        (SafeFileHandle pinnedExeHandle, string verifiedPath, string? requiredSha256) = ValidateAndPinBrowserExecutable(
            executablePath,
            expectedPhysicalExecutablePath,
            expectedSha256,
            requireStandardInstallLocation);

        HANDLE jobHandle = default;
        Process? process = null;
        CdpPipeClient? client = null;

        try
        {
            using (pinnedExeHandle)
            {
                (HANDLE createdJob, _, Process startedProcess) = StartProcessSuspendedIntoJob(
                    verifiedPath,
                    arguments,
                    crtReserved2: null,
                    inheritedHandles: null,
                    requiredSha256);

                jobHandle = createdJob;
                process = startedProcess;
            }

            long rootStartTicks = WindowIdentityResolver.GetProcessStartTimeUtcTicks(process.Id);
            (Uri wsUri, IPAddress verifiedAddress, int verifiedPort, int verifiedOwnerPid) =
                await LoopbackTcpOwnershipVerifier.DiscoverLoopbackWebSocketUriAsync(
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

            if (!LoopbackTcpOwnershipVerifier.VerifyLoopbackTcpListenerOwnedByProcessTree(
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
                              LoopbackTcpOwnershipVerifier.VerifyConnectedLoopbackConnectionOwnedByProcessTree(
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

    private static (SafeFileHandle PinnedHandle, string VerifiedPath, string? RequiredSha256) ValidateAndPinBrowserExecutable(
        string executablePath,
        string? expectedPhysicalExecutablePath,
        string? expectedSha256,
        bool requireStandardInstallLocation)
    {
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

        string? requiredSha256 = !string.IsNullOrWhiteSpace(expectedSha256) ? expectedSha256.Trim() : trust.FileSha256;
        return (pinnedExeHandle, trust.NormalizedPath, requiredSha256);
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
        if (arguments is null)
        {
            return null;
        }

        const string prefix = "--user-data-dir=";
        foreach (string arg in arguments)
        {
            if (arg is not null && arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return arg[prefix.Length..].Trim();
            }
        }

        return null;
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
