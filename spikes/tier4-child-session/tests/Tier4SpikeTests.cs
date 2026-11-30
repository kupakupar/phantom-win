using System.Xml.Linq;
using Xunit;

namespace PhantomWin.Spike.Tier4ChildSession.Tests;

public sealed class Tier4SpikeTests
{
    [Fact]
    public void ReadOnlyProbe_CapturesHostBaseline_WithoutEnablingChildSessions()
    {
        Tier4ProbeSnapshot snapshot = ReadOnlySystemProbe.Capture();

        Assert.NotEmpty(snapshot.OsAndRdp.CurrentBuild);
        Assert.True(snapshot.OsAndRdp.WtsIsChildSessionsEnabledCallOk);
        Assert.False(snapshot.OsAndRdp.ChildSessionsEnabled);
        Assert.False(snapshot.OsAndRdp.WtsGetChildSessionIdCallOk);
        Assert.Null(snapshot.OsAndRdp.ChildSessionId);
        Assert.Equal(1168, snapshot.OsAndRdp.WtsGetChildSessionIdLastError);

        Assert.True(snapshot.OsAndRdp.MstscaxDllPresent);
        Assert.True(snapshot.OsAndRdp.TermsrvDllPresent);
        Assert.True(snapshot.OsAndRdp.MsRdpClientComRegistered);

        Assert.True(snapshot.OsAndRdp.TermService.CanQueryStatus);
        Assert.False(snapshot.PermissionAndCredential.TerminalServerRegistryWriteProbe.CanOpenWritable);
        Assert.False(snapshot.OsAndRdp.TermService.CanOpenForStart);
        Assert.Equal(5, snapshot.OsAndRdp.TermService.OpenForStartWin32Error);

        Assert.True(snapshot.LicenseEvidence.RetailDefaultProfessionalRtfExists);
        Assert.True(snapshot.LicenseEvidence.ContainsOnePersonAtATimeClause);
        Assert.True(snapshot.LicenseEvidence.ContainsNoWorkaroundTechnicalRestrictionsClause);
        Assert.True(snapshot.LicenseEvidence.ContainsNoSimultaneousMultiUserNetworkClause);
    }

    [Fact]
    public void Evaluator_ReturnsDoNotDo_AndClosesIssue_OnCurrentHost()
    {
        Tier4ProbeSnapshot snapshot = ReadOnlySystemProbe.Capture();
        Tier4EvaluationReport report = Tier4DecisionEvaluator.Evaluate(snapshot);

        Assert.Equal(6, report.Criteria.Count);
        Assert.Equal(Tier4DecisionEvaluator.DecisionDoNot, report.OverallDecision);
        Assert.True(report.ShouldCloseIssue);
        Assert.Contains(report.Criteria, c => c.QuestionNumber == 1 && !c.Passed);
        Assert.Contains(report.Criteria, c => c.QuestionNumber == 3 && !c.Passed);
        Assert.Contains(report.Criteria, c => c.QuestionNumber == 5 && !c.Passed);
    }

    [Fact]
    public void DecisionRule_RequiresAllSixCriteriaToPass_OtherwiseClosesIssue()
    {
        Tier4ProbeSnapshot baseline = ReadOnlySystemProbe.Capture();

        List<CriterionAssessment> allSixPass = Enumerable.Range(1, 6)
            .Select(i => new CriterionAssessment(i, $"Q{i}", CriterionVerdict.Pass, true, "ok", ["evidence"]))
            .ToList();

        Tier4EvaluationReport passReport = Tier4DecisionEvaluator.EvaluateFromCriteria(baseline, allSixPass);
        Assert.Equal(Tier4DecisionEvaluator.DecisionDo, passReport.OverallDecision);
        Assert.False(passReport.ShouldCloseIssue);

        for (int failIndex = 0; failIndex < 6; failIndex++)
        {
            List<CriterionAssessment> oneBlocked = Enumerable.Range(1, 6)
                .Select(i => i == failIndex + 1
                    ? new CriterionAssessment(i, $"Q{i}", CriterionVerdict.Blocked, false, "blocked", ["evidence"])
                    : new CriterionAssessment(i, $"Q{i}", CriterionVerdict.Pass, true, "ok", ["evidence"]))
                .ToList();

            Tier4EvaluationReport failReport = Tier4DecisionEvaluator.EvaluateFromCriteria(baseline, oneBlocked);
            Assert.Equal(Tier4DecisionEvaluator.DecisionDoNot, failReport.OverallDecision);
            Assert.True(failReport.ShouldCloseIssue);
        }
    }

    [Fact]
    public void SpikeIsolation_NotIncludedInSolution_AndHasNoPhantomWinProjectRefs_AndNoBannedApis()
    {
        string spikeDir = FindSpikeDir();
        string repoRoot = Path.GetFullPath(Path.Combine(spikeDir, "..", ".."));

        string slnPath = Path.Combine(repoRoot, "PhantomWin.sln");
        Assert.True(File.Exists(slnPath));
        string slnContent = File.ReadAllText(slnPath);
        Assert.DoesNotContain("Tier4ChildSessionProbe", slnContent, StringComparison.OrdinalIgnoreCase);

        foreach (string csproj in Directory.GetFiles(spikeDir, "*.csproj", SearchOption.AllDirectories))
        {
            XDocument doc = XDocument.Load(csproj);
            string[] refs = doc.Descendants("ProjectReference")
                .Select(e => e.Attribute("Include")?.Value ?? string.Empty)
                .ToArray();

            foreach (string r in refs)
            {
                Assert.DoesNotContain("PhantomWin.", r, StringComparison.OrdinalIgnoreCase);
            }
        }

        string bannedSymbolsPath = Path.Combine(repoRoot, "BannedSymbols.txt");
        Assert.True(File.Exists(bannedSymbolsPath));
        string[] bannedWin32Apis =
        [
            "SetForeground" + "Window",
            "Set" + "Focus",
            "SetActive" + "Window",
            "BringWindow" + "ToTop",
            "SwitchTo" + "ThisWindow",
            "AttachThread" + "Input",
            "Send" + "Input",
            "SetCursor" + "Pos",
            "mouse_" + "event",
            "keybd_" + "event",
            "Open" + "Clipboard",
            "SetClipboard" + "Data",
            "Show" + "Window",
            "SetWindow" + "Pos",
            "SetWindow" + "Long",
            "WM_" + "ACTIVATE",
            "WM_" + "SETFOCUS"
        ];

        foreach (string csFile in Directory.GetFiles(spikeDir, "*.cs", SearchOption.AllDirectories))
        {
            if (csFile.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                csFile.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileName(csFile), "Tier4SpikeTests.cs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string source = File.ReadAllText(csFile);
            foreach (string banned in bannedWin32Apis)
            {
                Assert.DoesNotContain(banned, source, StringComparison.OrdinalIgnoreCase);
            }
        }

        string testSource = File.ReadAllText(Path.Combine(spikeDir, "tests", "Tier4SpikeTests.cs"));
        Assert.DoesNotContain("Dll" + "Import", testSource, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Library" + "Import", testSource, StringComparison.OrdinalIgnoreCase);

        string nativeMethodsSource = File.ReadAllText(Path.Combine(spikeDir, "NativeMethods.cs"));
        Assert.DoesNotContain("[" + "Dll" + "Import", nativeMethodsSource.Split('\n')
            .Where(l => l.Contains("WTSEnableChild" + "Sessions", StringComparison.OrdinalIgnoreCase))
            .Aggregate(string.Empty, (a, b) => a + b), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("extern bool WTSEnableChild" + "Sessions", nativeMethodsSource, StringComparison.OrdinalIgnoreCase);
    }

    private static string FindSpikeDir()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "Tier4ChildSessionProbe.csproj");
            if (File.Exists(candidate))
            {
                return dir.FullName;
            }

            string nested = Path.Combine(dir.FullName, "spikes", "tier4-child-session", "Tier4ChildSessionProbe.csproj");
            if (File.Exists(nested))
            {
                return Path.GetDirectoryName(nested)!;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Cannot locate spikes/tier4-child-session directory.");
    }
}
