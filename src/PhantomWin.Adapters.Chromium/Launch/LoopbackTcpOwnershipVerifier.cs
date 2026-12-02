using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using PhantomWin.Adapters.Chromium.Cdp;
using PhantomWin.Contracts.Errors;
using PhantomWin.Core.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Diagnostics.ToolHelp;

namespace PhantomWin.Adapters.Chromium.Launch;

/// <summary>
/// 本地回环 CDP 调试端点发现与进程树/Job Object TCP 归属核验器：
/// 基于 GetExtendedTcpTable (IPv4/IPv6) 与 IsProcessInJob 对监听套接字及已建连四元组执行 fail-closed 属主校验。
/// </summary>
internal static partial class LoopbackTcpOwnershipVerifier
{
    internal static async Task<(Uri WsUri, IPAddress VerifiedAddress, int VerifiedPort, int VerifiedOwnerPid)> DiscoverLoopbackWebSocketUriAsync(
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
}
