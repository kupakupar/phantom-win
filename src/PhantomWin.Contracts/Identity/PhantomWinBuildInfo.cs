using System.Reflection;

namespace PhantomWin.Contracts.Identity;

/// <summary>
/// Host 与 Worker 共享的单一构建标识与 IPC 协议版本权威来源（SSOT），
/// 用于 MCP serverInfo.version 暴露与更新激活门禁的 Ping 身份核对。
/// </summary>
public static class PhantomWinBuildInfo
{
    public const int IpcProtocolVersion = 1;
    public const string FallbackVersion = "1.0.0";

    public static string CurrentVersion { get; } = ResolveCurrentVersion();

    public static string CurrentSemanticVersion { get; } = StripBuildMetadata(CurrentVersion);

    private static string ResolveCurrentVersion()
    {
        Assembly asm = typeof(PhantomWinBuildInfo).Assembly;
        string? infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            return infoVer.Trim();
        }

        Version? asmVer = asm.GetName().Version;
        if (asmVer is not null)
        {
            return $"{asmVer.Major}.{asmVer.Minor}.{Math.Max(0, asmVer.Build)}";
        }

        return FallbackVersion;
    }

    internal static string StripBuildMetadata(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return FallbackVersion;
        }

        int plusIdx = version.IndexOf('+');
        string trimmed = plusIdx > 0 ? version[..plusIdx] : version;
        return string.IsNullOrWhiteSpace(trimmed) ? FallbackVersion : trimmed.Trim();
    }
}
