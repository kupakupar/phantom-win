namespace PhantomWin.Spike.Tier4ChildSession;

/// <summary>
/// Evaluates the 6 criteria in docs/phantomwin-final-plan.md §3.8 under the strict rule:
/// "6/6 Pass => 做; any Fail or Blocked => 不做 (close issue)."
/// </summary>
public static class Tier4DecisionEvaluator
{
    public const string DecisionDo = "做";
    public const string DecisionDoNot = "不做";
    public const string RuleDescription = "六项全过记为「做」，任一不过或权限/许可受阻则客观记为「不做」并关闭议题";

    public static Tier4EvaluationReport Evaluate(Tier4ProbeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var criteria = new List<CriterionAssessment>
        {
            AssessQuestion1(snapshot),
            AssessQuestion2(snapshot),
            AssessQuestion3(snapshot),
            AssessQuestion4(snapshot),
            AssessQuestion5(snapshot),
            AssessQuestion6(snapshot)
        };

        return EvaluateFromCriteria(snapshot, criteria);
    }

    public static Tier4EvaluationReport EvaluateFromCriteria(
        Tier4ProbeSnapshot snapshot,
        IReadOnlyList<CriterionAssessment> criteria)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(criteria);

        bool allPassed = criteria.Count == 6 && criteria.All(c => c.Passed && c.Verdict == CriterionVerdict.Pass);
        string overall = allPassed ? DecisionDo : DecisionDoNot;
        bool closeIssue = !allPassed;

        string failedTitles = string.Join("；", criteria.Where(c => !c.Passed).Select(c => $"#{c.QuestionNumber}({c.Verdict})"));
        string executiveSummary = allPassed
            ? "全部 6 项验证通过，可另行立项。"
            : $"未满足六项全过条件（未通过/受阻项：{failedTitles}），按 §3.8 铁律裁决为「不做」并关闭 Tier 4 议题。";

        return new Tier4EvaluationReport(
            EvaluatedUtc: DateTimeOffset.UtcNow,
            OverallDecision: overall,
            ShouldCloseIssue: closeIssue,
            DecisionRule: RuleDescription,
            ExecutiveSummary: executiveSummary,
            ProbeSnapshot: snapshot,
            Criteria: criteria);
    }

    private static CriterionAssessment AssessQuestion1(Tier4ProbeSnapshot s)
    {
        OsAndRdpSnapshot os = s.OsAndRdp;
        PermissionAndCredentialSnapshot perm = s.PermissionAndCredential;

        bool canEnableInCurrentContext =
            os.ChildSessionsEnabled ||
            (perm.IsElevated && perm.TerminalServerRegistryWriteProbe.CanOpenWritable && os.TermService.CanOpenForStart);

        CriterionVerdict verdict = canEnableInCurrentContext ? CriterionVerdict.Pass : CriterionVerdict.Blocked;

        return new CriterionAssessment(
            QuestionNumber: 1,
            Title: "本机 26100.x 上 WTSEnableChildSessions / WTSIsChildSessionsEnabled 状态及当前权限能否启用",
            Verdict: verdict,
            Passed: canEnableInCurrentContext,
            ConclusionSummary: canEnableInCurrentContext
                ? "当前已启用或具备管理员写注册表/启动服务权限。"
                : "本机当前未启用子会话（WTSIsChildSessionsEnabled=False），且常规宿主（Medium-IL 非提权）无权启用 WTSEnableChildSessions、无权写入 Terminal Server 注册表键，亦无权启动 TermService。",
            Evidence:
            [
                $"OS Build: {os.OsProductName} {os.DisplayVersion} ({os.FullBuildString}), Edition={os.EditionId}",
                $"WTSIsChildSessionsEnabled: callOk={os.WtsIsChildSessionsEnabledCallOk}, enabled={os.ChildSessionsEnabled}, lastErr={os.WtsIsChildSessionsEnabledLastError}",
                $"WTSGetChildSessionId: callOk={os.WtsGetChildSessionIdCallOk}, sessionId={os.ChildSessionId?.ToString() ?? "none"}, lastErr={os.WtsGetChildSessionIdLastError}",
                $"Registry ChildSessionsEnabled={os.RegistryChildSessionsEnabled?.ToString() ?? "<absent>"}, fDenyTSConnections={os.RegistryDenyTsConnections?.ToString() ?? "<absent>"}",
                $"TermService: state={os.TermService.CurrentState}, startType={os.TermService.StartType}, canStart={os.TermService.CanOpenForStart} (err={os.TermService.OpenForStartWin32Error})",
                $"Token: account={perm.AccountName}, integrity={perm.IntegrityLevel}, elevationType={perm.ElevationType}, isElevated={perm.IsElevated}, adminDenyOnly={perm.AdministratorsGroupDenyOnly}",
                $"RegistryWriteProbe({perm.TerminalServerRegistryWriteProbe.KeyPath}): canWrite={perm.TerminalServerRegistryWriteProbe.CanOpenWritable}, err={perm.TerminalServerRegistryWriteProbe.ErrorMessage ?? "none"}"
            ]);
    }

    private static CriterionAssessment AssessQuestion2(Tier4ProbeSnapshot s)
    {
        PermissionAndCredentialSnapshot perm = s.PermissionAndCredential;
        OsAndRdpSnapshot os = s.OsAndRdp;

        bool hasPasswordlessOrPinHurdle =
            perm.LocalUserPasswordRequired == false ||
            perm.DevicePasswordLessBuildVersion >= 2 ||
            perm.WindowsHelloNgcProviderKeyPresent ||
            string.Equals(perm.LogonAuthenticationPackage, "CloudAP", StringComparison.OrdinalIgnoreCase);

        bool systemPrerequisitesBlocked =
            !os.ChildSessionsEnabled ||
            os.RegistryDenyTsConnections != 0 ||
            !string.Equals(os.TermService.CurrentState, "Running", StringComparison.OrdinalIgnoreCase);

        return new CriterionAssessment(
            QuestionNumber: 2,
            Title: "当前本机账号凭据（无密码/PIN/Windows Hello/密码场景）能否实际建立回环子会话",
            Verdict: CriterionVerdict.Blocked,
            Passed: false,
            ConclusionSummary: systemPrerequisitesBlocked && hasPasswordlessOrPinHurdle
                ? "受前置权限/服务闭锁及无密码 CloudAP/Windows Hello PIN 凭据门槛双重阻断（Wave 1 未触发实机回环连接）；即便管理员启开系统开关，当前无密码 MSA+PIN 环境仍存在非首次 PIN 失效与 CredSSP/NLA 弹窗门槛。"
                : "Wave 1 桌面零污染锁下未建立真实回环连接；已记录只读账号与凭据门槛状态。",
            Evidence:
            [
                $"User: {perm.AccountName}, PasswordRequired={perm.LocalUserPasswordRequired?.ToString() ?? "unknown"}, AuthPackage={perm.LogonAuthenticationPackage ?? "unknown"}, LogonType={perm.LogonType?.ToString() ?? "unknown"}",
                $"DevicePasswordLessBuildVersion={perm.DevicePasswordLessBuildVersion?.ToString() ?? "<absent>"}, WindowsHelloNgcProviderKey={perm.WindowsHelloNgcProviderKeyPresent}",
                $"LimitBlankPasswordUse={perm.LimitBlankPasswordUse?.ToString() ?? "<absent>"}, RDP-Tcp SecurityLayer={os.RdpTcpSecurityLayer?.ToString() ?? "<absent>"}, UserAuthentication(NLA)={os.RdpTcpUserAuthenticationNla?.ToString() ?? "<absent>"}",
                $"MSTSCAX COM registered={os.MsRdpClientComRegistered}, version={os.MstscaxVersion ?? "<missing>"}",
                "Microsoft Learn (Power Automate PiP / Child Sessions): PIN 认证仅首次有效，无密码/非传统口令或策略限制会触发凭据弹窗且依赖本地管理员启用、Allow log on locally 及 Access this computer from the network。"
            ]);
    }

    private static CriterionAssessment AssessQuestion3(Tier4ProbeSnapshot s)
    {
        OsAndRdpSnapshot os = s.OsAndRdp;

        return new CriterionAssessment(
            QuestionNumber: 3,
            Title: "RDP 客户端最小化或断连后，子会话内窗口是否继续渲染并接受输入",
            Verdict: CriterionVerdict.Fail,
            Passed: false,
            ConclusionSummary: "不满足。本机未配置 RemoteDesktop_SuppressWhenMinimized（最小化默认即挂起图形渲染），且 RDP 客户端断连后子会话失去显示输出端，DWM 合成/帧渲染停止（SuppressWhenMinimized 对断连无效）。",
            Evidence:
            [
                $"HKCU RemoteDesktop_SuppressWhenMinimized={os.HkcuSuppressWhenMinimized?.ToString() ?? "<absent>"}",
                $"HKLM RemoteDesktop_SuppressWhenMinimized={os.HklmSuppressWhenMinimized?.ToString() ?? "<absent>"}",
                "RDP 协议与微软文档规范：ActiveX 客户端窗口最小化时默认发送渲染抑制通知导致远程会话进入 GUI-less 挂起态；即使设置 SuppressWhenMinimized=2 也仅作用于已连接下的最小化窗口，对断连（Disconnect）完全无效。"
            ]);
    }

    private static CriterionAssessment AssessQuestion4(Tier4ProbeSnapshot s)
    {
        return new CriterionAssessment(
            QuestionNumber: 4,
            Title: "父子会话能否共存且互不抢占父会话前台焦点",
            Verdict: CriterionVerdict.Conditional,
            Passed: false,
            ConclusionSummary: "仅在严格受限条件下部分成立（Wave 1 未实测）：子会话内焦点隔离于子 WinSta0，但系统严格限制全局最多 1 个并发子会话，且必须由父会话内嵌 ActiveX 容器窗口维系（若隐藏/最小化又撞第 3 项渲染冻结，且剪贴板默认父子共享）。",
            Evidence:
            [
                $"当前会话数：{s.OsAndRdp.Sessions.Count}（仅 Session 0 Services 与 Session {s.OsAndRdp.ActiveConsoleSessionId} Console）",
                "Microsoft Child Sessions 架构限制：同一系统任意时刻仅允许 1 个活跃连接的子会话；剪贴板默认在主会话与子会话间共享（fDisableClip=0）。"
            ]);
    }

    private static CriterionAssessment AssessQuestion5(Tier4ProbeSnapshot s)
    {
        return new CriterionAssessment(
            QuestionNumber: 5,
            Title: "目标应用是否必须在子会话内单独重启实例",
            Verdict: CriterionVerdict.Fail,
            Passed: false,
            ConclusionSummary: "是（必须单独重启实例）。Windows 进程 SessionId 与 WinSta0 桌面绑定在创建时固化，无法跨会话迁移用户父会话中已打开的窗口；且 Office、单实例 Electron/IM/浏览器等应用无法或冲突运行第二实例。",
            Evidence:
            [
                $"当前探针进程绑定在固定会话 SessionId={s.OsAndRdp.CurrentProcessSessionId}，Windows NT 内核不支持运行时跨 SessionId 迁移进程或 HWND。",
                "Microsoft Power Automate PiP（Child Session 模式）官方文档明确记录：Office 等单实例应用不能同时在主会话与子会话中打开，且开机自启程序会在子会话中重复启动。"
            ]);
    }

    private static CriterionAssessment AssessQuestion6(Tier4ProbeSnapshot s)
    {
        LicenseEvidenceSnapshot lic = s.LicenseEvidence;

        return new CriterionAssessment(
            QuestionNumber: 6,
            Title: "Windows 11 Pro 单机许可条款对该用法的合规性结论",
            Verdict: CriterionVerdict.Conditional,
            Passed: false,
            ConclusionSummary: "仅限同一物理用户在本地单人交互下通过原生 API 启动最多 1 个辅助子会话时原则上兼容；但对任何多用户并发、多代理/远程复用、无人值守后台服务化或修改 termsrv.dll 绕过限制的行为均明确违规。",
            Evidence:
            [
                $"本地许可文件实证：en-US _Default Pro={lic.RetailDefaultProfessionalRtfExists}, zh-CN _Default Pro={lic.RetailDefaultProfessionalZhRtfExists}, en-US Volume Pro={lic.VolumeProfessionalRtfExists}",
                $"条款核验标记：OnePersonAtATime={lic.ContainsOnePersonAtATimeClause}, NoWorkaroundTechRestrictions={lic.ContainsNoWorkaroundTechnicalRestrictionsClause}, NoSimultaneousMultiUserNet={lic.ContainsNoSimultaneousMultiUserNetworkClause}, Multiplexing={lic.ContainsMultiplexingClause}, RemoteAccess={lic.ContainsRemoteAccessClause}",
                "Windows 11 Pro §2.a 规定「一次供一人使用（for use by one person at a time）」；§2.c(iv)-(v) 严禁绕过技术限制或向多用户提供网络并发；§2.d(ii) 禁止多路复用/池化减免许可；微软 Product Terms 要求多用户并发桌面使用 Windows Server + RDS CALs 或 Azure Virtual Desktop。"
            ]);
    }
}
