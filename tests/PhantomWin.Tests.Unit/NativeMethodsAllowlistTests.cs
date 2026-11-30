using System.IO;
using Xunit;

namespace PhantomWin.Tests.Unit;

public sealed class NativeMethodsAllowlistTests
{
    private static readonly string[] BannedWin32ApiBaseNames =
    [
        "SetForegroundWindow",
        "SetFocus",
        "SetActiveWindow",
        "BringWindowToTop",
        "SwitchToThisWindow",
        "AttachThreadInput",
        "SendInput",
        "SetCursorPos",
        "mouse_event",
        "keybd_event",
        "OpenClipboard",
        "SetClipboardData",
        "ShowWindow",
        "ShowWindowAsync",
        "SetWindowPos",
        "SetWindowLongPtr",
        "SetWindowLong"
    ];

    private static readonly HashSet<string> BannedTokens = BuildBannedTokenSet();

    [Fact]
    public void AllSrcNativeMethodsFiles_ContainNoBannedWin32Apis()
    {
        string repoRoot = TestRepoLocator.FindRepoRoot();
        string srcRoot = Path.Combine(repoRoot, "src");
        Assert.True(Directory.Exists(srcRoot), $"目录不存在: {srcRoot}");

        string[] nativeMethodsFiles = Directory.GetFiles(srcRoot, "NativeMethods.txt", SearchOption.AllDirectories);
        Assert.NotEmpty(nativeMethodsFiles);

        string coreAllowlist = Path.Combine(srcRoot, "PhantomWin.Core", "NativeMethods.txt");
        Assert.Contains(nativeMethodsFiles, p => string.Equals(Path.GetFullPath(p), Path.GetFullPath(coreAllowlist), StringComparison.OrdinalIgnoreCase));

        foreach (string file in nativeMethodsFiles)
        {
            string[] lines = File.ReadAllLines(file);
            List<string> violations = FindBannedEntries(lines);
            Assert.True(violations.Count == 0,
                $"在 {Path.GetRelativePath(repoRoot, file)} 中发现禁用 Win32 API: {string.Join(", ", violations)}");
        }
    }

    [Fact]
    public void BannedDetection_CatchesExactAndAnsiWideVariants()
    {
        string[] maliciousLines =
        [
            "# comment",
            "// another comment",
            "IsWindow",
            "SetForegroundWindow",
            "SetWindowLongPtrW",
            "SetWindowLongA",
            "ShowWindow",
            "IUIAutomationElement::SetFocus"
        ];

        List<string> violations = FindBannedEntries(maliciousLines);
        Assert.Equal(5, violations.Count);
        Assert.Contains("SetForegroundWindow", violations);
        Assert.Contains("SetWindowLongPtrW", violations);
        Assert.Contains("SetWindowLongA", violations);
        Assert.Contains("ShowWindow", violations);
        Assert.Contains("IUIAutomationElement::SetFocus", violations);
    }

    [Fact]
    public void ManagedBannedSymbolsFile_ExistsAtRepoRootAndContainsCriticalRules()
    {
        string repoRoot = TestRepoLocator.FindRepoRoot();
        string bannedSymbolsPath = Path.Combine(repoRoot, "BannedSymbols.txt");
        Assert.True(File.Exists(bannedSymbolsPath), $"缺少托管禁用符号文件: {bannedSymbolsPath}");

        string content = File.ReadAllText(bannedSymbolsPath);
        Assert.Contains("System.Windows.Forms.SendKeys", content, StringComparison.Ordinal);
        Assert.Contains("System.Windows.Forms.Clipboard", content, StringComparison.Ordinal);
        Assert.Contains("System.Windows.Clipboard", content, StringComparison.Ordinal);
        Assert.Contains("System.Windows.Forms.Cursor.Position", content, StringComparison.Ordinal);
        Assert.Contains("System.Windows.Automation.AutomationElement", content, StringComparison.Ordinal);
        Assert.Contains("System.Windows.Window.Activate", content, StringComparison.Ordinal);
        Assert.Contains("System.Windows.Forms.Form.Activate", content, StringComparison.Ordinal);
    }

    internal static List<string> FindBannedEntries(IEnumerable<string> lines)
    {
        var violations = new List<string>();
        foreach (string raw in lines)
        {
            string trimmed = raw.Trim();
            if (string.IsNullOrEmpty(trimmed) ||
                trimmed.StartsWith('#') ||
                trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            // 去除行尾注释
            int commentIdx = trimmed.IndexOf("//", StringComparison.Ordinal);
            if (commentIdx >= 0)
            {
                trimmed = trimmed[..commentIdx].Trim();
            }

            commentIdx = trimmed.IndexOf('#');
            if (commentIdx >= 0)
            {
                trimmed = trimmed[..commentIdx].Trim();
            }

            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            // 兼容接口::方法 或 命名空间.方法 写法
            string symbolTail = trimmed;
            int scopeIdx = trimmed.LastIndexOf("::", StringComparison.Ordinal);
            if (scopeIdx >= 0)
            {
                symbolTail = trimmed[(scopeIdx + 2)..];
            }
            else
            {
                int dotIdx = trimmed.LastIndexOf('.');
                if (dotIdx >= 0)
                {
                    symbolTail = trimmed[(dotIdx + 1)..];
                }
            }

            if (BannedTokens.Contains(trimmed) || BannedTokens.Contains(symbolTail))
            {
                violations.Add(trimmed);
            }
        }

        return violations;
    }

    private static HashSet<string> BuildBannedTokenSet()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string api in BannedWin32ApiBaseNames)
        {
            set.Add(api);
            set.Add(api + "A");
            set.Add(api + "W");
        }

        return set;
    }
}
