using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PhantomWin.Spike.Tier4ChildSession;

/// <summary>
/// Collects purely read-only evidence from the local Windows host without altering sessions, registry, or services.
/// </summary>
public static partial class ReadOnlySystemProbe
{
    private const string TerminalServerKeyPath = @"SYSTEM\CurrentControlSet\Control\Terminal Server";
    private const string RdpTcpKeyPath = @"SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp";
    private const string TerminalServerClientKeyPath = @"Software\Microsoft\Terminal Server Client";
    private const string LsaKeyPath = @"SYSTEM\CurrentControlSet\Control\Lsa";
    private const string PasswordLessDeviceKeyPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\PasswordLess\Device";
    private const string NgcCredentialProviderBasePath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Authentication\Credential Providers\{D6886603-9D2F-4EB2-B667-1971041FA96B}";
    private const string AdministratorsSid = "S-1-5-32-544";

    public static Tier4ProbeSnapshot Capture()
    {
        return new Tier4ProbeSnapshot(
            CapturedUtc: DateTimeOffset.UtcNow,
            OsAndRdp: CaptureOsAndRdp(),
            PermissionAndCredential: CapturePermissionAndCredential(),
            LicenseEvidence: CaptureLicenseEvidence());
    }

    private static OsAndRdpSnapshot CaptureOsAndRdp()
    {
        string productName = ReadRegistryString(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "ProductName") ?? string.Empty;
        string editionId = ReadRegistryString(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "EditionID") ?? string.Empty;
        string displayVersion = ReadRegistryString(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DisplayVersion") ?? string.Empty;
        string currentBuild = ReadRegistryString(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuild") ?? string.Empty;
        int? ubr = ReadRegistryDword(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "UBR");
        string fullBuild = ubr.HasValue ? $"{currentBuild}.{ubr.Value}" : currentBuild;

        bool isEnabledOk = NativeMethods.WTSIsChildSessionsEnabled(out bool childEnabled);
        int isEnabledErr = isEnabledOk ? 0 : Marshal.GetLastWin32Error();

        bool childIdOk = NativeMethods.WTSGetChildSessionId(out uint childId);
        int childIdErr = childIdOk ? 0 : Marshal.GetLastWin32Error();

        uint activeConsoleSessionId = NativeMethods.WTSGetActiveConsoleSessionId();
        uint currentPid = (uint)Environment.ProcessId;
        _ = NativeMethods.ProcessIdToSessionId(currentPid, out uint currentSessionId);

        string sys32 = Environment.SystemDirectory;
        string mstscaxPath = Path.Combine(sys32, "mstscax.dll");
        string termsrvPath = Path.Combine(sys32, "termsrv.dll");

        bool mstscaxExists = File.Exists(mstscaxPath);
        string? mstscaxVer = mstscaxExists ? FileVersionInfo.GetVersionInfo(mstscaxPath).FileVersion : null;

        bool termsrvExists = File.Exists(termsrvPath);
        string? termsrvVer = termsrvExists ? FileVersionInfo.GetVersionInfo(termsrvPath).FileVersion : null;

        using RegistryKey? msRdpComKey = Registry.ClassesRoot.OpenSubKey(@"CLSID\{7CACBD7B-0D99-468F-AC33-22E495C0AFE5}");
        bool msRdpComRegistered = msRdpComKey is not null;

        return new OsAndRdpSnapshot(
            OsProductName: productName,
            EditionId: editionId,
            DisplayVersion: displayVersion,
            CurrentBuild: currentBuild,
            UpdateBuildRevision: ubr,
            FullBuildString: fullBuild,
            WtsIsChildSessionsEnabledCallOk: isEnabledOk,
            ChildSessionsEnabled: childEnabled,
            WtsIsChildSessionsEnabledLastError: isEnabledErr,
            WtsGetChildSessionIdCallOk: childIdOk,
            ChildSessionId: childIdOk ? childId : null,
            WtsGetChildSessionIdLastError: childIdErr,
            ActiveConsoleSessionId: activeConsoleSessionId,
            CurrentProcessSessionId: currentSessionId,
            RegistryChildSessionsEnabled: ReadRegistryDword(Registry.LocalMachine, TerminalServerKeyPath, "ChildSessionsEnabled"),
            RegistryDenyTsConnections: ReadRegistryDword(Registry.LocalMachine, TerminalServerKeyPath, "fDenyTSConnections"),
            RegistrySingleSessionPerUser: ReadRegistryDword(Registry.LocalMachine, TerminalServerKeyPath, "fSingleSessionPerUser"),
            RegistryAllowRemoteRpc: ReadRegistryDword(Registry.LocalMachine, TerminalServerKeyPath, "AllowRemoteRPC"),
            RdpTcpSecurityLayer: ReadRegistryDword(Registry.LocalMachine, RdpTcpKeyPath, "SecurityLayer"),
            RdpTcpUserAuthenticationNla: ReadRegistryDword(Registry.LocalMachine, RdpTcpKeyPath, "UserAuthentication"),
            HkcuSuppressWhenMinimized: ReadRegistryDword(Registry.CurrentUser, TerminalServerClientKeyPath, "RemoteDesktop_SuppressWhenMinimized"),
            HklmSuppressWhenMinimized: ReadRegistryDword(Registry.LocalMachine, TerminalServerClientKeyPath, "RemoteDesktop_SuppressWhenMinimized"),
            MstscaxDllPresent: mstscaxExists,
            MstscaxVersion: mstscaxVer,
            TermsrvDllPresent: termsrvExists,
            TermsrvVersion: termsrvVer,
            MsRdpClientComRegistered: msRdpComRegistered,
            TermService: ProbeServiceAccess("TermService"),
            UmRdpService: ProbeServiceAccess("UmRdpService"),
            SessionEnvService: ProbeServiceAccess("SessionEnv"),
            Sessions: EnumerateSessions());
    }

    private static PermissionAndCredentialSnapshot CapturePermissionAndCredential()
    {
        WindowsIdentity identity = WindowsIdentity.GetCurrent();
        string accountName = identity.Name;
        string? currentUserSid = identity.User?.Value;

        (string elevationType, bool isElevated, string integrityLevel, bool adminPresent, bool adminDenyOnly) = ProbeCurrentToken();

        RegistryAccessProbe writeProbe = ProbeRegistryWriteAccess(Registry.LocalMachine, TerminalServerKeyPath);

        (bool? passwordRequired, uint? userFlags, uint? passwordAgeSeconds) = ProbeLocalUserInfo(Environment.UserName);
        (string? authPkg, uint? logonType) = ProbeInteractiveLogonAuthPackage(Environment.UserName);

        bool ngcKeyPresent = false;
        if (!string.IsNullOrEmpty(currentUserSid))
        {
            using RegistryKey? ngcUserKey = Registry.LocalMachine.OpenSubKey($@"{NgcCredentialProviderBasePath}\{currentUserSid}");
            ngcKeyPresent = ngcUserKey is not null;
        }

        return new PermissionAndCredentialSnapshot(
            AccountName: accountName,
            ElevationType: elevationType,
            IsElevated: isElevated,
            IntegrityLevel: integrityLevel,
            AdministratorsGroupPresent: adminPresent,
            AdministratorsGroupDenyOnly: adminDenyOnly,
            TerminalServerRegistryWriteProbe: writeProbe,
            LocalUserPasswordRequired: passwordRequired,
            LocalUserFlags: userFlags,
            PasswordAgeSeconds: passwordAgeSeconds,
            LogonAuthenticationPackage: authPkg,
            LogonType: logonType,
            LimitBlankPasswordUse: ReadRegistryDword(Registry.LocalMachine, LsaKeyPath, "LimitBlankPasswordUse"),
            DevicePasswordLessBuildVersion: ReadRegistryDword(Registry.LocalMachine, PasswordLessDeviceKeyPath, "DevicePasswordLessBuildVersion"),
            WindowsHelloNgcProviderKeyPresent: ngcKeyPresent);
    }

    private static LicenseEvidenceSnapshot CaptureLicenseEvidence()
    {
        string sys32 = Environment.SystemDirectory;
        string enDefault = Path.Combine(sys32, "en-US", "Licenses", "_Default", "Professional", "license.rtf");
        string zhDefault = Path.Combine(sys32, "zh-CN", "Licenses", "_Default", "Professional", "license.rtf");
        string enVolume = Path.Combine(sys32, "en-US", "Licenses", "Volume", "Professional", "license.rtf");
        string zhVolume = Path.Combine(sys32, "zh-CN", "Licenses", "Volume", "Professional", "license.rtf");

        bool enDefaultExists = File.Exists(enDefault);
        string plainText = enDefaultExists ? NormalizeRtfToPlainText(File.ReadAllText(enDefault, Encoding.UTF8)) : string.Empty;

        return new LicenseEvidenceSnapshot(
            RetailDefaultProfessionalRtfExists: enDefaultExists,
            RetailDefaultProfessionalZhRtfExists: File.Exists(zhDefault),
            VolumeProfessionalRtfExists: File.Exists(enVolume),
            VolumeProfessionalZhRtfExists: File.Exists(zhVolume),
            ContainsOnePersonAtATimeClause: plainText.Contains("for use by one person at a time", StringComparison.OrdinalIgnoreCase),
            ContainsNoWorkaroundTechnicalRestrictionsClause: plainText.Contains("work around any technical restrictions or limitations", StringComparison.OrdinalIgnoreCase),
            ContainsNoSimultaneousMultiUserNetworkClause: plainText.Contains("simultaneous use by more than one user over a network", StringComparison.OrdinalIgnoreCase),
            ContainsMultiplexingClause: plainText.Contains("multiplex or pool connections", StringComparison.OrdinalIgnoreCase),
            ContainsRemoteAccessClause: plainText.Contains("Remote access", StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeRtfToPlainText(string rtfContent)
    {
        string noGroups = RtfControlWordRegex().Replace(rtfContent, " ");
        string collapsed = MultiWhitespaceRegex().Replace(noGroups.Replace("{", " ").Replace("}", " "), " ");
        return collapsed;
    }

    [GeneratedRegex(@"\\[a-zA-Z]+-?\d*\s?|\\'([0-9a-fA-F]{2})|\\.")]
    private static partial Regex RtfControlWordRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();

    private static IReadOnlyList<WtsSessionRecord> EnumerateSessions()
    {
        var list = new List<WtsSessionRecord>();
        if (!NativeMethods.WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out IntPtr pSessions, out uint count) || pSessions == IntPtr.Zero)
        {
            return list;
        }

        try
        {
            int structSize = Marshal.SizeOf<NativeMethods.WTS_SESSION_INFOW>();
            for (uint i = 0; i < count; i++)
            {
                IntPtr entryPtr = IntPtr.Add(pSessions, checked((int)i * structSize));
                var info = Marshal.PtrToStructure<NativeMethods.WTS_SESSION_INFOW>(entryPtr);
                string station = Marshal.PtrToStringUni(info.pWinStationName) ?? string.Empty;
                string? user = QuerySessionString(info.SessionId, NativeMethods.WTSUserName);
                string? domain = QuerySessionString(info.SessionId, NativeMethods.WTSDomainName);

                list.Add(new WtsSessionRecord(
                    SessionId: info.SessionId,
                    StationName: station,
                    State: info.State.ToString(),
                    UserName: string.IsNullOrEmpty(user) ? null : user,
                    DomainName: string.IsNullOrEmpty(domain) ? null : domain));
            }
        }
        finally
        {
            NativeMethods.WTSFreeMemory(pSessions);
        }

        return list;
    }

    private static string? QuerySessionString(uint sessionId, int infoClass)
    {
        if (!NativeMethods.WTSQuerySessionInformationW(IntPtr.Zero, sessionId, infoClass, out IntPtr buf, out uint bytes) || buf == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            if (bytes < 2)
            {
                return null;
            }
            return Marshal.PtrToStringUni(buf);
        }
        finally
        {
            NativeMethods.WTSFreeMemory(buf);
        }
    }

    private static ServiceAccessProbe ProbeServiceAccess(string serviceName)
    {
        string currentState = "Unknown";
        string startType = "Unknown";
        bool canQuery = false;
        bool canStart = false;
        int startErr = 0;

        IntPtr scm = NativeMethods.OpenSCManagerW(null, null, NativeMethods.SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero)
        {
            return new ServiceAccessProbe(serviceName, currentState, startType, false, false, Marshal.GetLastWin32Error());
        }

        try
        {
            IntPtr svcQuery = NativeMethods.OpenServiceW(scm, serviceName, NativeMethods.SERVICE_QUERY_STATUS | NativeMethods.SERVICE_QUERY_CONFIG);
            if (svcQuery != IntPtr.Zero)
            {
                canQuery = true;
                try
                {
                    currentState = QueryServiceStateName(svcQuery);
                    startType = QueryServiceStartTypeName(svcQuery);
                }
                finally
                {
                    NativeMethods.CloseServiceHandle(svcQuery);
                }
            }

            IntPtr svcStart = NativeMethods.OpenServiceW(scm, serviceName, NativeMethods.SERVICE_START);
            if (svcStart != IntPtr.Zero)
            {
                canStart = true;
                NativeMethods.CloseServiceHandle(svcStart);
            }
            else
            {
                startErr = Marshal.GetLastWin32Error();
            }
        }
        finally
        {
            NativeMethods.CloseServiceHandle(scm);
        }

        return new ServiceAccessProbe(serviceName, currentState, startType, canQuery, canStart, startErr);
    }

    private static string QueryServiceStateName(IntPtr hService)
    {
        uint size = (uint)Marshal.SizeOf<NativeMethods.SERVICE_STATUS_PROCESS>();
        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (!NativeMethods.QueryServiceStatusEx(hService, NativeMethods.SC_STATUS_PROCESS_INFO, buf, size, out _))
            {
                return "Unknown";
            }

            var status = Marshal.PtrToStructure<NativeMethods.SERVICE_STATUS_PROCESS>(buf);
            return status.dwCurrentState switch
            {
                1 => "Stopped",
                2 => "StartPending",
                3 => "StopPending",
                4 => "Running",
                5 => "ContinuePending",
                6 => "PausePending",
                7 => "Paused",
                _ => $"State({status.dwCurrentState})"
            };
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static string QueryServiceStartTypeName(IntPtr hService)
    {
        _ = NativeMethods.QueryServiceConfigW(hService, IntPtr.Zero, 0, out uint needed);
        if (needed == 0)
        {
            return "Unknown";
        }

        IntPtr buf = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!NativeMethods.QueryServiceConfigW(hService, buf, needed, out _))
            {
                return "Unknown";
            }

            var cfg = Marshal.PtrToStructure<NativeMethods.QUERY_SERVICE_CONFIGW>(buf);
            return cfg.dwStartType switch
            {
                0 => "Boot",
                1 => "System",
                2 => "Automatic",
                3 => "Manual",
                4 => "Disabled",
                _ => $"StartType({cfg.dwStartType})"
            };
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static (string ElevationType, bool IsElevated, string IntegrityLevel, bool AdminPresent, bool AdminDenyOnly) ProbeCurrentToken()
    {
        if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(), NativeMethods.TOKEN_QUERY, out IntPtr token))
        {
            return ("Unknown", false, "Unknown", false, false);
        }

        try
        {
            string elevationType = QueryElevationType(token);
            bool isElevated = QueryTokenIsElevated(token);
            string integrity = QueryIntegrityLevel(token);
            (bool adminPresent, bool adminDenyOnly) = QueryAdminGroupState(token);
            return (elevationType, isElevated, integrity, adminPresent, adminDenyOnly);
        }
        finally
        {
            NativeMethods.CloseHandle(token);
        }
    }

    private static string QueryElevationType(IntPtr token)
    {
        int size = sizeof(int);
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (!NativeMethods.GetTokenInformation(token, NativeMethods.TOKEN_INFORMATION_CLASS.TokenElevationType, buf, (uint)size, out _))
            {
                return "Unknown";
            }

            var val = (NativeMethods.TOKEN_ELEVATION_TYPE)Marshal.ReadInt32(buf);
            return val.ToString();
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static bool QueryTokenIsElevated(IntPtr token)
    {
        int size = Marshal.SizeOf<NativeMethods.TOKEN_ELEVATION>();
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (!NativeMethods.GetTokenInformation(token, NativeMethods.TOKEN_INFORMATION_CLASS.TokenElevation, buf, (uint)size, out _))
            {
                return false;
            }

            var elev = Marshal.PtrToStructure<NativeMethods.TOKEN_ELEVATION>(buf);
            return elev.TokenIsElevated != 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static string QueryIntegrityLevel(IntPtr token)
    {
        _ = NativeMethods.GetTokenInformation(token, NativeMethods.TOKEN_INFORMATION_CLASS.TokenIntegrityLevel, IntPtr.Zero, 0, out uint needed);
        if (needed == 0)
        {
            return "Unknown";
        }

        IntPtr buf = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!NativeMethods.GetTokenInformation(token, NativeMethods.TOKEN_INFORMATION_CLASS.TokenIntegrityLevel, buf, needed, out _))
            {
                return "Unknown";
            }

            var label = Marshal.PtrToStructure<NativeMethods.TOKEN_MANDATORY_LABEL>(buf);
            byte subAuthCount = Marshal.ReadByte(NativeMethods.GetSidSubAuthorityCount(label.Label.Sid));
            if (subAuthCount == 0)
            {
                return "Unknown";
            }

            uint rid = (uint)Marshal.ReadInt32(NativeMethods.GetSidSubAuthority(label.Label.Sid, (uint)(subAuthCount - 1)));
            return rid switch
            {
                0x0000 => "Untrusted",
                0x1000 => "Low",
                0x2000 => "Medium",
                0x2100 => "MediumPlus",
                0x3000 => "High",
                0x4000 => "System",
                _ => $"RID(0x{rid:X})"
            };
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static (bool AdminPresent, bool AdminDenyOnly) QueryAdminGroupState(IntPtr token)
    {
        _ = NativeMethods.GetTokenInformation(token, NativeMethods.TOKEN_INFORMATION_CLASS.TokenGroups, IntPtr.Zero, 0, out uint needed);
        if (needed == 0)
        {
            return (false, false);
        }

        IntPtr buf = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!NativeMethods.GetTokenInformation(token, NativeMethods.TOKEN_INFORMATION_CLASS.TokenGroups, buf, needed, out _))
            {
                return (false, false);
            }

            uint groupCount = (uint)Marshal.ReadInt32(buf);
            int firstOffset = IntPtr.Size == 8 ? 8 : 4;
            int entrySize = Marshal.SizeOf<NativeMethods.SID_AND_ATTRIBUTES>();

            for (uint i = 0; i < groupCount; i++)
            {
                IntPtr entryPtr = IntPtr.Add(buf, firstOffset + checked((int)i * entrySize));
                var group = Marshal.PtrToStructure<NativeMethods.SID_AND_ATTRIBUTES>(entryPtr);
                if (!NativeMethods.ConvertSidToStringSidW(group.Sid, out IntPtr strSidPtr))
                {
                    continue;
                }

                string? sidStr;
                try
                {
                    sidStr = Marshal.PtrToStringUni(strSidPtr);
                }
                finally
                {
                    NativeMethods.LocalFree(strSidPtr);
                }

                if (string.Equals(sidStr, AdministratorsSid, StringComparison.Ordinal))
                {
                    bool denyOnly = (group.Attributes & NativeMethods.SE_GROUP_USE_FOR_DENY_ONLY) != 0;
                    return (true, denyOnly);
                }
            }

            return (false, false);
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static RegistryAccessProbe ProbeRegistryWriteAccess(RegistryKey root, string subKeyPath)
    {
        using RegistryKey? readOnly = root.OpenSubKey(subKeyPath, writable: false);
        if (readOnly is null)
        {
            return new RegistryAccessProbe($@"{root.Name}\{subKeyPath}", false, false, "Registry key does not exist.");
        }

        try
        {
            using RegistryKey? writable = root.OpenSubKey(subKeyPath, writable: true);
            return new RegistryAccessProbe($@"{root.Name}\{subKeyPath}", true, writable is not null, writable is null ? "Returned null." : null);
        }
        catch (Exception ex)
        {
            return new RegistryAccessProbe($@"{root.Name}\{subKeyPath}", true, false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static (bool? PasswordRequired, uint? Flags, uint? PasswordAgeSeconds) ProbeLocalUserInfo(string username)
    {
        uint rc = NativeMethods.NetUserGetInfo(null, username, 1, out IntPtr buf);
        if (rc != 0 || buf == IntPtr.Zero)
        {
            return (null, null, null);
        }

        try
        {
            var info = Marshal.PtrToStructure<NativeMethods.USER_INFO_1>(buf);
            bool passwordRequired = (info.usri1_flags & NativeMethods.UF_PASSWD_NOTREQD) == 0;
            return (passwordRequired, info.usri1_flags, info.usri1_password_age);
        }
        finally
        {
            NativeMethods.NetApiBufferFree(buf);
        }
    }

    private static (string? AuthenticationPackage, uint? LogonType) ProbeInteractiveLogonAuthPackage(string expectedUserName)
    {
        int ntStatus = NativeMethods.LsaEnumerateLogonSessions(out uint count, out IntPtr luidList);
        if (ntStatus != 0 || luidList == IntPtr.Zero)
        {
            return (null, null);
        }

        try
        {
            int luidSize = Marshal.SizeOf<NativeMethods.LUID>();
            for (uint i = 0; i < count; i++)
            {
                IntPtr luidPtr = IntPtr.Add(luidList, checked((int)i * luidSize));
                if (NativeMethods.LsaGetLogonSessionData(luidPtr, out IntPtr dataPtr) != 0 || dataPtr == IntPtr.Zero)
                {
                    continue;
                }

                try
                {
                    var data = Marshal.PtrToStructure<NativeMethods.SECURITY_LOGON_SESSION_DATA>(dataPtr);
                    if (data.LogonType is not (2 or 10 or 11))
                    {
                        continue;
                    }

                    string? user = ReadLsaString(data.UserName);
                    if (!string.Equals(user, expectedUserName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string? authPkg = ReadLsaString(data.AuthenticationPackage);
                    if (!string.IsNullOrEmpty(authPkg))
                    {
                        return (authPkg, data.LogonType);
                    }
                }
                finally
                {
                    NativeMethods.LsaFreeReturnBuffer(dataPtr);
                }
            }

            return (null, null);
        }
        finally
        {
            NativeMethods.LsaFreeReturnBuffer(luidList);
        }
    }

    private static string? ReadLsaString(NativeMethods.LSA_UNICODE_STRING lsaStr)
    {
        if (lsaStr.Length == 0 || lsaStr.Buffer == IntPtr.Zero)
        {
            return null;
        }

        return Marshal.PtrToStringUni(lsaStr.Buffer, lsaStr.Length / 2);
    }

    private static string? ReadRegistryString(RegistryKey root, string path, string valueName)
    {
        using RegistryKey? key = root.OpenSubKey(path, writable: false);
        return key?.GetValue(valueName)?.ToString();
    }

    private static int? ReadRegistryDword(RegistryKey root, string path, string valueName)
    {
        using RegistryKey? key = root.OpenSubKey(path, writable: false);
        object? value = key?.GetValue(valueName);
        return value is int i ? i : null;
    }
}
