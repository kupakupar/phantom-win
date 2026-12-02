using System.Text.Json;
using System.Text.Json.Serialization;
using PhantomWin.Contracts.Configuration;

namespace PhantomWin.Host.Audit;

public sealed record AuditLogEntry(
    DateTimeOffset TimestampUtc,
    string ToolName,
    string? OperationId,
    string? WindowRef,
    string? Action,
    string? ElementRef,
    string? ValuePreview,
    string Status,
    string Reason,
    double DurationMs,
    string? Detail = null);

/// <summary>
/// 审计日志记录器：将工具调用摘要以 JSONL 追加落盘，自动剥离密码内容并截断过长参数值（<= 64 字符）。
/// </summary>
public sealed class AuditLogger
{
    public const int MaxValuePreviewLength = 64;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly string _auditFilePath;
    private readonly string? _auditDir;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _sync = new();
    private bool _directoryEnsured;

    public AuditLogger(string? auditFilePath = null, TimeProvider? timeProvider = null)
    {
        _auditFilePath = ResolveAuditFilePath(auditFilePath);
        _auditDir = Path.GetDirectoryName(_auditFilePath);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string AuditFilePath => _auditFilePath;

    public static string ResolveAuditFilePath(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Path.GetFullPath(explicitPath.Trim());
        }

        string? envDir = Environment.GetEnvironmentVariable(PhantomWinEnvironment.LedgerDirEnvVar);
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            return Path.Combine(Path.GetFullPath(envDir.Trim()), "audit.jsonl");
        }

        return PhantomWinEnvironment.GetDefaultLocalAppDataPath("audit", "audit.jsonl");
    }

    public static string? SanitizeValuePreview(string? value, bool isSensitivePassword)
    {
        if (value is null)
        {
            return null;
        }

        if (isSensitivePassword)
        {
            return "[REDACTED]";
        }

        return value.Length <= MaxValuePreviewLength
            ? value
            : string.Concat(value.AsSpan(0, MaxValuePreviewLength), "...");
    }

    public void Log(
        string toolName,
        string? operationId,
        string? windowRef,
        string? action,
        string? elementRef,
        string? rawValue,
        bool isSensitivePassword,
        string status,
        string reason,
        double durationMs,
        string? detail = null)
    {
        var entry = new AuditLogEntry(
            TimestampUtc: _timeProvider.GetUtcNow(),
            ToolName: toolName,
            OperationId: operationId,
            WindowRef: windowRef,
            Action: action,
            ElementRef: elementRef,
            ValuePreview: SanitizeValuePreview(rawValue, isSensitivePassword),
            Status: status,
            Reason: reason,
            DurationMs: Math.Round(durationMs, 2),
            Detail: detail);

        byte[] utf8Json = JsonSerializer.SerializeToUtf8Bytes(entry, JsonOptions);
        byte[] lineBuf = System.Buffers.ArrayPool<byte>.Shared.Rent(utf8Json.Length + 1);
        try
        {
            utf8Json.AsSpan().CopyTo(lineBuf);
            lineBuf[utf8Json.Length] = (byte)'\n';
            int total = utf8Json.Length + 1;

            lock (_sync)
            {
                if (!_directoryEnsured && !string.IsNullOrWhiteSpace(_auditDir))
                {
                    Directory.CreateDirectory(_auditDir);
                    _directoryEnsured = true;
                }

                try
                {
                    using FileStream fs = new(_auditFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    fs.Write(lineBuf, 0, total);
                }
                catch (DirectoryNotFoundException) when (!string.IsNullOrWhiteSpace(_auditDir))
                {
                    Directory.CreateDirectory(_auditDir);
                    _directoryEnsured = true;
                    using FileStream fs = new(_auditFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    fs.Write(lineBuf, 0, total);
                }
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(lineBuf);
        }
    }
}
