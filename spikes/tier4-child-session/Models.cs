using System.Text.Json.Serialization;

namespace PhantomWin.Spike.Tier4ChildSession;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum CriterionVerdict
{
    Pass,
    Fail,
    Blocked,
    Conditional
}

public sealed record WtsSessionRecord(
    uint SessionId,
    string StationName,
    string State,
    string? UserName,
    string? DomainName);

public sealed record ServiceAccessProbe(
    string ServiceName,
    string CurrentState,
    string StartType,
    bool CanQueryStatus,
    bool CanOpenForStart,
    int OpenForStartWin32Error);

public sealed record RegistryAccessProbe(
    string KeyPath,
    bool Exists,
    bool CanOpenWritable,
    string? ErrorMessage);

public sealed record OsAndRdpSnapshot(
    string OsProductName,
    string EditionId,
    string DisplayVersion,
    string CurrentBuild,
    int? UpdateBuildRevision,
    string FullBuildString,
    bool WtsIsChildSessionsEnabledCallOk,
    bool ChildSessionsEnabled,
    int WtsIsChildSessionsEnabledLastError,
    bool WtsGetChildSessionIdCallOk,
    uint? ChildSessionId,
    int WtsGetChildSessionIdLastError,
    uint ActiveConsoleSessionId,
    uint CurrentProcessSessionId,
    int? RegistryChildSessionsEnabled,
    int? RegistryDenyTsConnections,
    int? RegistrySingleSessionPerUser,
    int? RegistryAllowRemoteRpc,
    int? RdpTcpSecurityLayer,
    int? RdpTcpUserAuthenticationNla,
    int? HkcuSuppressWhenMinimized,
    int? HklmSuppressWhenMinimized,
    bool MstscaxDllPresent,
    string? MstscaxVersion,
    bool TermsrvDllPresent,
    string? TermsrvVersion,
    bool MsRdpClientComRegistered,
    ServiceAccessProbe TermService,
    ServiceAccessProbe UmRdpService,
    ServiceAccessProbe SessionEnvService,
    IReadOnlyList<WtsSessionRecord> Sessions);

public sealed record PermissionAndCredentialSnapshot(
    string AccountName,
    string ElevationType,
    bool IsElevated,
    string IntegrityLevel,
    bool AdministratorsGroupPresent,
    bool AdministratorsGroupDenyOnly,
    RegistryAccessProbe TerminalServerRegistryWriteProbe,
    bool? LocalUserPasswordRequired,
    uint? LocalUserFlags,
    uint? PasswordAgeSeconds,
    string? LogonAuthenticationPackage,
    uint? LogonType,
    int? LimitBlankPasswordUse,
    int? DevicePasswordLessBuildVersion,
    bool WindowsHelloNgcProviderKeyPresent);

public sealed record LicenseEvidenceSnapshot(
    bool RetailDefaultProfessionalRtfExists,
    bool RetailDefaultProfessionalZhRtfExists,
    bool VolumeProfessionalRtfExists,
    bool VolumeProfessionalZhRtfExists,
    bool ContainsOnePersonAtATimeClause,
    bool ContainsNoWorkaroundTechnicalRestrictionsClause,
    bool ContainsNoSimultaneousMultiUserNetworkClause,
    bool ContainsMultiplexingClause,
    bool ContainsRemoteAccessClause);

public sealed record Tier4ProbeSnapshot(
    DateTimeOffset CapturedUtc,
    OsAndRdpSnapshot OsAndRdp,
    PermissionAndCredentialSnapshot PermissionAndCredential,
    LicenseEvidenceSnapshot LicenseEvidence);

public sealed record CriterionAssessment(
    int QuestionNumber,
    string Title,
    CriterionVerdict Verdict,
    bool Passed,
    string ConclusionSummary,
    IReadOnlyList<string> Evidence);

public sealed record Tier4EvaluationReport(
    DateTimeOffset EvaluatedUtc,
    string OverallDecision,
    bool ShouldCloseIssue,
    string DecisionRule,
    string ExecutiveSummary,
    Tier4ProbeSnapshot ProbeSnapshot,
    IReadOnlyList<CriterionAssessment> Criteria);
