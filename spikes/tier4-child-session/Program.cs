using System.Text.Encodings.Web;
using System.Text.Json;

namespace PhantomWin.Spike.Tier4ChildSession;

public static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static int Main(string[] args)
    {
        string? outputPath = null;
        bool jsonOnly = false;

        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--json", StringComparison.OrdinalIgnoreCase))
            {
                jsonOnly = true;
            }
            else if (string.Equals(args[i], "--out", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                outputPath = args[++i];
            }
        }

        Tier4ProbeSnapshot snapshot = ReadOnlySystemProbe.Capture();
        Tier4EvaluationReport report = Tier4DecisionEvaluator.Evaluate(snapshot);
        string json = JsonSerializer.Serialize(report, JsonOptions);

        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(outputPath, json);
        }

        if (jsonOnly)
        {
            Console.WriteLine(json);
            return 0;
        }

        Console.WriteLine("=== PhantomWin Tier 4 子会话只读可行性探针 (Wave 1 零桌面污染模式) ===");
        Console.WriteLine($"采集时间 (UTC): {report.ProbeSnapshot.CapturedUtc:O}");
        Console.WriteLine($"系统版本: {report.ProbeSnapshot.OsAndRdp.OsProductName} {report.ProbeSnapshot.OsAndRdp.DisplayVersion} ({report.ProbeSnapshot.OsAndRdp.FullBuildString})");
        Console.WriteLine($"最终裁决: {report.OverallDecision} (关闭议题={report.ShouldCloseIssue})");
        Console.WriteLine($"裁决摘要: {report.ExecutiveSummary}");
        Console.WriteLine();

        foreach (CriterionAssessment c in report.Criteria)
        {
            Console.WriteLine($"[{c.QuestionNumber}] {c.Title}");
            Console.WriteLine($"    判定={c.Verdict} (Passed={c.Passed}) -> {c.ConclusionSummary}");
        }

        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            Console.WriteLine();
            Console.WriteLine($"已写出可复现只读探测 JSON: {Path.GetFullPath(outputPath)}");
        }

        return 0;
    }
}
