using System.IO;
using System.Reflection;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ModelContextProtocol.Server;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Core.Identity;
using PhantomWin.Host.Tools;
using PhantomWin.Policy;
using Xunit;

namespace PhantomWin.Tests.Unit;

public sealed class ArchitectureTests
{
    private const int DefaultMaxSourceFileLines = 1350;

    /// <summary>
    /// 已深度治理的核心入口与底层门面文件严格棘轮上限（全仓零遗留豁免，严禁再次膨胀为上帝文件）。
    /// </summary>
    private static readonly Dictionary<string, int> StrictCoreModuleLineCeilings = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PhantomWin.Worker/Program.cs"] = 400,
        ["PhantomWin.Host/Tools/PhantomWinMcpTools.cs"] = 600,
        ["PhantomWin.Worker/Browser/BrowserHostService.cs"] = 700,
        ["PhantomWin.Guard/GuardMonitor.cs"] = 850,
        ["PhantomWin.Core/Identity/WindowIdentityResolver.cs"] = 650,
        ["PhantomWin.Worker/DirectInputFallback.cs"] = 950,
        ["PhantomWin.Adapters.Chromium/Launch/Win32ProcessBackend.cs"] = 850,
        ["PhantomWin.Uia/UiaEngine.cs"] = 750
    };

    [Fact]
    public void ContractsProject_TargetsNet10OnlyAndHasZeroExternalOrProjectReferences()
    {
        string repoRoot = TestRepoLocator.FindRepoRoot();
        string contractsCsproj = Path.Combine(repoRoot, "src", "PhantomWin.Contracts", "PhantomWin.Contracts.csproj");
        Assert.True(File.Exists(contractsCsproj), $"找不到契约工程: {contractsCsproj}");

        ProjectSpec spec = ParseProject(contractsCsproj);
        Assert.Equal("net10.0", spec.TargetFramework);
        Assert.Empty(spec.TargetFrameworks);
        Assert.Empty(spec.ProjectReferences);
        Assert.Empty(spec.PackageReferences);
    }

    [Fact]
    public void ProbeProject_DoesNotReferenceGuardOrHostOrWorker()
    {
        string repoRoot = TestRepoLocator.FindRepoRoot();
        string probeCsproj = Path.Combine(repoRoot, "tools", "PhantomWin.Probe", "PhantomWin.Probe.csproj");
        Assert.True(File.Exists(probeCsproj), $"找不到 Probe 工程: {probeCsproj}");

        ProjectSpec spec = ParseProject(probeCsproj);
        AssertForbiddenReferences(spec, [
            "PhantomWin.Guard",
            "PhantomWin.Host",
            "PhantomWin.Worker",
            "PhantomWin.Policy",
            "PhantomWin.Uia",
            "PhantomWin.Capture",
            "PhantomWin.Ocr",
            "PhantomWin.Adapters."
        ]);
    }

    [Fact]
    public void CoreProject_OnlyDependsOnContracts()
    {
        string repoRoot = TestRepoLocator.FindRepoRoot();
        string coreCsproj = Path.Combine(repoRoot, "src", "PhantomWin.Core", "PhantomWin.Core.csproj");
        Assert.True(File.Exists(coreCsproj), $"找不到 Core 工程: {coreCsproj}");

        ProjectSpec spec = ParseProject(coreCsproj);
        Assert.Equal("net10.0-windows10.0.26100.0", spec.TargetFramework);
        Assert.All(spec.ProjectReferences, r =>
            Assert.Equal("PhantomWin.Contracts", r, StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void AllSrcAndToolsProjects_EnforceDependencyDirectionRules()
    {
        string repoRoot = TestRepoLocator.FindRepoRoot();
        Dictionary<string, ProjectSpec> projects = LoadProjects(
            Path.Combine(repoRoot, "src"),
            Path.Combine(repoRoot, "tools"));

        if (projects.TryGetValue("PhantomWin.Guard", out ProjectSpec? guard))
        {
            AssertForbiddenReferences(guard, [
                "PhantomWin.Uia",
                "PhantomWin.Capture",
                "PhantomWin.Ocr",
                "PhantomWin.Adapters.",
                "PhantomWin.Worker",
                "PhantomWin.Host",
                "PhantomWin.Probe"
            ]);
        }

        if (projects.TryGetValue("PhantomWin.Policy", out ProjectSpec? policy))
        {
            AssertForbiddenReferences(policy, [
                "PhantomWin.Uia",
                "PhantomWin.Capture",
                "PhantomWin.Ocr",
                "PhantomWin.Adapters.",
                "PhantomWin.Worker",
                "PhantomWin.Host",
                "PhantomWin.Probe"
            ]);
        }

        if (projects.TryGetValue("PhantomWin.Host", out ProjectSpec? host))
        {
            AssertForbiddenReferences(host, [
                "PhantomWin.Uia",
                "PhantomWin.Capture",
                "PhantomWin.Ocr",
                "PhantomWin.Adapters.",
                "PhantomWin.Worker",
                "PhantomWin.Probe"
            ]);
        }

        if (projects.TryGetValue("PhantomWin.Worker", out ProjectSpec? worker))
        {
            AssertForbiddenReferences(worker, [
                "PhantomWin.Policy",
                "PhantomWin.Guard",
                "PhantomWin.Host",
                "PhantomWin.Probe"
            ]);
            Assert.DoesNotContain("ModelContextProtocol", worker.PackageReferences, StringComparer.OrdinalIgnoreCase);
        }

        foreach (var (name, spec) in projects)
        {
            if (name.Equals("PhantomWin.Uia", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("PhantomWin.Capture", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("PhantomWin.Ocr", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("PhantomWin.Adapters.", StringComparison.OrdinalIgnoreCase))
            {
                AssertForbiddenReferences(spec, [
                    "PhantomWin.Guard",
                    "PhantomWin.Policy",
                    "PhantomWin.Host",
                    "PhantomWin.Worker",
                    "PhantomWin.Probe"
                ]);
                Assert.DoesNotContain("ModelContextProtocol", spec.PackageReferences, StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public void AllSrcAndToolsProjects_FormStrictAcyclicDag()
    {
        string repoRoot = TestRepoLocator.FindRepoRoot();
        Dictionary<string, ProjectSpec> projects = LoadProjects(
            Path.Combine(repoRoot, "src"),
            Path.Combine(repoRoot, "tools"));

        // Kahn 拓扑排序：若存在任意循环依赖则未访问节点数 > 0
        var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var dependents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in projects.Keys)
        {
            inDegree[name] = 0;
            dependents[name] = [];
        }

        foreach (var (name, spec) in projects)
        {
            foreach (string dep in spec.ProjectReferences)
            {
                if (!projects.ContainsKey(dep))
                {
                    continue;
                }

                dependents[dep].Add(name);
                inDegree[name]++;
            }
        }

        var queue = new Queue<string>(inDegree.Where(kv => kv.Value == 0).Select(kv => kv.Key));
        int visited = 0;
        while (queue.Count > 0)
        {
            string node = queue.Dequeue();
            visited++;
            foreach (string next in dependents[node])
            {
                inDegree[next]--;
                if (inDegree[next] == 0)
                {
                    queue.Enqueue(next);
                }
            }
        }

        Assert.Equal(projects.Count, visited);
    }

    [Fact]
    public void DirectoryBuildProps_EnforcesNullableAndTreatWarningsAsErrors()
    {
        string repoRoot = TestRepoLocator.FindRepoRoot();
        string propsPath = Path.Combine(repoRoot, "Directory.Build.props");
        Assert.True(File.Exists(propsPath));

        XDocument doc = XDocument.Load(propsPath);
        string? nullable = doc.Descendants("Nullable").FirstOrDefault()?.Value.Trim();
        string? warningsAsErrors = doc.Descendants("TreatWarningsAsErrors").FirstOrDefault()?.Value.Trim();

        Assert.Equal("enable", nullable, ignoreCase: true);
        Assert.Equal("true", warningsAsErrors, ignoreCase: true);
    }

    [Fact]
    public void ProductionAssemblies_OnlyContainCanonicalJsonSerializerContexts()
    {
        // 通过真实反射加载生产程序集，强制全仓库仅存在 PhantomWinJsonContext（IPC/契约）与 PolicyJsonContext（策略配置）两套序列化上下文，
        // 从根本上杜绝在 Host / Worker 再次滋生局部阴影 JsonSerializerContext。
        Assembly[] productionAssemblies =
        [
            typeof(PhantomWinJsonContext).Assembly,
            typeof(WindowIdentityResolver).Assembly,
            typeof(PolicyJsonContext).Assembly,
            typeof(PhantomWinMcpTools).Assembly,
            typeof(PhantomWin.Worker.Program).Assembly,
            typeof(PhantomWin.Uia.UiaEngine).Assembly,
            typeof(PhantomWin.Capture.WgcCaptureEngine).Assembly,
            typeof(PhantomWin.Ocr.WindowsMediaOcrEngine).Assembly,
            typeof(PhantomWin.Guard.GuardMonitor).Assembly,
            typeof(PhantomWin.Adapters.Win32Msg.CoordinateClickDispatcher).Assembly
        ];

        string[] contextNames = productionAssemblies
            .Distinct()
            .SelectMany(a => a.GetTypes())
            .Where(t => !t.IsAbstract && typeof(JsonSerializerContext).IsAssignableFrom(t))
            .Select(t => t.FullName!)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        string[] expected =
        [
            typeof(PhantomWinJsonContext).FullName!,
            typeof(PolicyJsonContext).FullName!
        ];
        Array.Sort(expected, StringComparer.Ordinal);

        Assert.Equal(expected, contextNames);
    }

    [Fact]
    public void SourceCode_HasZeroShadowIpcDtosAndDuplicateIpcJsonContexts()
    {
        string[] forbiddenSymbols =
        [
            "HostCaptureFrameRequest",
            "WorkerCaptureFrameRequest",
            "HostRunOcrRequest",
            "WorkerRunOcrRequest",
            "HostRunOcrResponse",
            "WorkerRunOcrResponse",
            "HostObserveSomRequest",
            "WorkerObserveSomRequest",
            "HostObserveSomResponse",
            "WorkerObserveSomResponse",
            "HostOcrLineDto",
            "WorkerOcrLineDto",
            "HostOcrBoundTargetDto",
            "WorkerOcrBoundTargetDto",
            "HostM2JsonContext",
            "WorkerLocalJsonContext"
        ];

        var violations = new List<string>();
        foreach (var (relPath, content) in EnumerateSrcCSharpFiles())
        {
            foreach (string symbol in forbiddenSymbols)
            {
                if (content.Contains(symbol, StringComparison.Ordinal))
                {
                    violations.Add($"{relPath} 重新引入了已淘汰阴影 IPC 类型 '{symbol}'");
                }
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void BrowserCatalog_MatchesExecutableTrustValidatorApprovedManagedBrowsers()
    {
        var catalogSet = new HashSet<string>(BrowserCatalog.ManagedChromiumBrowserExeNames, StringComparer.OrdinalIgnoreCase);
        var validatorSet = new HashSet<string>(ExecutableTrustValidator.ApprovedManagedBrowserExeNames, StringComparer.OrdinalIgnoreCase);
        Assert.True(
            catalogSet.SetEquals(validatorSet),
            $"BrowserCatalog.ManagedChromiumBrowserExeNames ({string.Join(",", catalogSet)}) 与 ExecutableTrustValidator.ApprovedManagedBrowserExeNames ({string.Join(",", validatorSet)}) 不一致。");
    }

    [Fact]
    public void SourceCode_EnforcesBrowserCatalogSingleSourceOfTruth()
    {
        // 禁止在 FrameworkClassification / ExecutableTrustValidator / 安装路径探测表之外再拼装多浏览器可执行文件名集合
        var browserExeLiteral = new Regex(@"""(?:chrome|msedge|firefox|brave|opera|vivaldi|arc)\.exe""", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        var allowedPathProbers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PhantomWin.Contracts/Identity/FrameworkClassification.cs",
            "PhantomWin.Core/Identity/ExecutableTrustValidator.cs"
        };

        var violations = new List<string>();
        foreach (var (relPath, content) in EnumerateSrcCSharpFiles())
        {
            if (allowedPathProbers.Contains(relPath))
            {
                continue;
            }

            var distinctBrowsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in browserExeLiteral.Matches(content))
            {
                distinctBrowsers.Add(m.Value);
            }

            if (distinctBrowsers.Count >= 2)
            {
                violations.Add($"{relPath} 重复枚举了多个浏览器可执行文件名（{string.Join(", ", distinctBrowsers)}），请统一复用 BrowserCatalog。");
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void SourceCode_EnforcesChromiumFrameworkSingleSourceOfTruth()
    {
        // 覆盖任意顺序的 `is ... or ...` 以及 `== ... || ...` Chromium 族多枚举手写链
        var rawOrChain = new Regex(
            @"WindowFramework\.(?:Chromium|Electron|WebView2|Cef)\s+or\s+WindowFramework\.(?:Chromium|Electron|WebView2|Cef)",
            RegexOptions.Compiled);
        var rawEqChain = new Regex(
            @"==\s*WindowFramework\.(?:Chromium|Electron|WebView2|Cef)\s*\|\|[^\n]*WindowFramework\.(?:Chromium|Electron|WebView2|Cef)",
            RegexOptions.Compiled);

        var violations = new List<string>();
        foreach (var (relPath, content) in EnumerateSrcCSharpFiles())
        {
            if (relPath.Equals("PhantomWin.Contracts/Identity/FrameworkClassification.cs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string codeOnly = StripSingleLineComments(content);
            if (rawOrChain.IsMatch(codeOnly) || rawEqChain.IsMatch(codeOnly))
            {
                violations.Add($"{relPath} 存在手写 Chromium/Electron/Cef/WebView2 框架枚举组合判断，请统一调用 WindowFrameworkExtensions。");
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void SourceCode_EnforcesExecutionTierSingleSourceOfTruth()
    {
        string[] forbiddenLiterals =
        [
            "\"Tier1-UIA\"",
            "\"Tier2-Win32Msg\"",
            "\"Tier3-ChromiumCDP\"",
            "\"Tier4-DirectFallback\""
        ];

        var violations = new List<string>();
        foreach (var (relPath, content) in EnumerateSrcCSharpFiles())
        {
            if (relPath.Equals("PhantomWin.Contracts/Identity/FrameworkClassification.cs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string[] lines = content.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.StartsWith("//", StringComparison.Ordinal) ||
                    trimmed.StartsWith("[Description(", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (string literal in forbiddenLiterals)
                {
                    if (trimmed.Contains(literal, StringComparison.Ordinal))
                    {
                        violations.Add($"{relPath}:{i + 1} 硬编码了通道魔法字面量 {literal}，请使用 ExecutionTiers 常量。");
                    }
                }
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void SourceCode_EnforcesSecurityPrimitivesSingleSourceOfTruth()
    {
        var esPasswordLiteral = new Regex(
            @"(?:(?:Es_?Password|esPassword|password)\w*\s*=\s*0x0*20\b|&\s*0x0*20u?\b)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        var failOpenUipi = new Regex(
            @"!=\s*IntegrityLevel\.Unknown\s*&&[^\n;]*>\s*[A-Za-z_]\w*",
            RegexOptions.Compiled);

        var violations = new List<string>();
        foreach (var (relPath, content) in EnumerateSrcCSharpFiles())
        {
            string codeOnly = StripSingleLineComments(content);
            if (!relPath.Equals("PhantomWin.Core/Identity/SecurityPrimitives.cs", StringComparison.OrdinalIgnoreCase) &&
                esPasswordLiteral.IsMatch(codeOnly))
            {
                violations.Add($"{relPath} 存在散落的 ES_PASSWORD (0x20) 常量或位掩码判断，请统一复用 SecurityPrimitives。");
            }

            if (failOpenUipi.IsMatch(codeOnly))
            {
                violations.Add($"{relPath} 存在非 fail-closed 的 UIPI Unknown 放行写法，请统一调用 SecurityPrimitives.IsIntegrityElevatedOrUnknown。");
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void SourceCode_EnforcesPhantomWinEnvironmentSingleSourceOfTruth()
    {
        var rawEnvLiteral = new Regex(@"\$?""PHANTOMWIN_", RegexOptions.Compiled);
        var usesAppDataFolder = new Regex(@"SpecialFolder\.(?:Local)?ApplicationData\b", RegexOptions.Compiled);
        var combinesPhantomWinDir = new Regex(@"Path\.Combine\s*\([^\n;]*""PhantomWin""", RegexOptions.Compiled);

        var violations = new List<string>();
        foreach (var (relPath, content) in EnumerateSrcCSharpFiles())
        {
            if (relPath.Equals("PhantomWin.Contracts/Configuration/PhantomWinEnvironment.cs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string codeOnly = StripSingleLineComments(content);
            if (rawEnvLiteral.IsMatch(codeOnly))
            {
                violations.Add($"{relPath} 硬编码了 PHANTOMWIN_* 环境变量字面量，请统一引用 PhantomWinEnvironment 常量。");
            }

            if (usesAppDataFolder.IsMatch(codeOnly) && combinesPhantomWinDir.IsMatch(codeOnly))
            {
                violations.Add($"{relPath} 手工拼接了 AppData/PhantomWin 目录，请统一调用 PhantomWinEnvironment 路径解析辅助方法。");
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void SourceCode_EnforcesCanonicalJsonSerializerOptions()
    {
        var allowedSpecializedOptionFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PhantomWin.Contracts/Serialization/PhantomWinJsonOptions.cs",
            "PhantomWin.Host/Audit/AuditLogger.cs",
            "PhantomWin.Host/Tools/CompactFormatter.cs",
            "PhantomWin.Host/Tools/PhantomWinMcpTools.Flow.Contracts.cs"
        };
        var adHocJsonOptions = new Regex(
            @"(?:new\s+JsonSerializerOptions\s*(?:\(\s*(?!PhantomWinJsonOptions\.)|\{)|JsonSerializerOptions\s+\w+\s*(?:\{\s*get;\s*\}\s*)?=\s*new\s*\()",
            RegexOptions.Compiled);

        var violations = new List<string>();
        foreach (var (relPath, content) in EnumerateSrcCSharpFiles())
        {
            if (allowedSpecializedOptionFiles.Contains(relPath))
            {
                continue;
            }

            string codeOnly = StripSingleLineComments(content);
            if (adHocJsonOptions.IsMatch(codeOnly))
            {
                violations.Add($"{relPath} 构造了零散 JsonSerializerOptions，请统一复用 PhantomWinJsonOptions。");
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void SourceCode_RestrictsRawNativeImportsToApprovedInteropBoundaryFiles()
    {
        var approvedInteropFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PhantomWin.Worker/DirectInputNative.cs",
            "PhantomWin.Capture/D3D11DeviceHost.cs",
            "PhantomWin.Core/Identity/ExecutableTrustValidator.cs",
            "PhantomWin.Adapters.Chromium/Launch/LoopbackTcpOwnershipVerifier.cs"
        };
        var rawImportAttr = new Regex(
            @"(?:\[[^\]]*\b(?:DllImport|LibraryImport)\s*\(|\bNativeLibrary\.GetExport\s*\()",
            RegexOptions.Compiled);

        var violations = new List<string>();
        foreach (var (relPath, content) in EnumerateSrcCSharpFiles())
        {
            if (approvedInteropFiles.Contains(relPath))
            {
                continue;
            }

            string codeOnly = StripSingleLineComments(content);
            if (rawImportAttr.IsMatch(codeOnly))
            {
                violations.Add($"{relPath} 引入了未经批准的原始 [DllImport]/[LibraryImport]/NativeLibrary.GetExport，请优先使用受控 CsWin32 NativeMethods.txt 或隔离在已审批互操作边界文件内。");
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void SourceCode_EnforcesFileSizeAndGodFileRegressionCeilings()
    {
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var violations = new List<string>();

        foreach (var (relPath, content) in EnumerateSrcCSharpFiles())
        {
            seenFiles.Add(relPath);
            int lineCount = content.Split('\n').Length;

            if (StrictCoreModuleLineCeilings.TryGetValue(relPath, out int strictCeiling))
            {
                if (lineCount > strictCeiling)
                {
                    violations.Add($"{relPath} 行数={lineCount} 超出核心模块严格上限 ({strictCeiling})。");
                }

                continue;
            }

            if (lineCount > DefaultMaxSourceFileLines)
            {
                violations.Add($"{relPath} 行数={lineCount} 超出全仓零豁免上限 ({DefaultMaxSourceFileLines})，请按职责拆分为高内聚模块。");
            }
        }

        // 确保严格棘轮清单中不存在已删除或改名的僵尸路径
        foreach (string tracked in StrictCoreModuleLineCeilings.Keys)
        {
            if (!seenFiles.Contains(tracked))
            {
                violations.Add($"核心棘轮文件 '{tracked}' 已不存在，请同步更新 StrictCoreModuleLineCeilings。");
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void McpServerTools_PreservesExactNinePublicToolContractSnapshot()
    {
        // 锁定全部 9 项公开 MCP 工具的名称、只读/破坏性/幂等/结构化属性及有序参数契约（参数名、类型与默认可选性）
        // 注：ModelContextProtocol SDK 规范中未显式指定 Destructive 时默认值为 true
        var expectedContracts = new Dictionary<string, (bool ReadOnly, bool Destructive, bool Idempotent, bool UseStructuredContent, string[] Params)>(StringComparer.Ordinal)
        {
            ["list_windows"] = (true, true, true, true,
            [
                "filter:String:opt",
                "includeUnauthorized:Boolean:opt",
                "includeProfile:Boolean:opt"
            ]),
            ["inspect_window_profile"] = (true, true, true, true,
            [
                "windowRef:String:req"
            ]),
            ["operation_status"] = (true, true, true, true,
            [
                "operationId:String:req"
            ]),
            ["observe"] = (true, true, false, true,
            [
                "windowRef:String:req",
                "mode:String:opt",
                "query:String:opt",
                "elementRef:String:opt",
                "sinceSnapshotId:String:opt",
                "maxNodes:Int32:opt",
                "maxDepth:Int32:opt",
                "region:String:opt",
                "includeTree:Boolean:opt",
                "interactiveOnly:Boolean:opt",
                "maxImageEdge:Int32:opt",
                "includeImage:Boolean:opt",
                "upscale2x:Boolean:opt",
                "ct:CancellationToken:opt"
            ]),
            ["wait_for"] = (true, true, false, true,
            [
                "windowRef:String:req",
                "condition:String:req",
                "queryOrProperty:String:opt",
                "expectedValue:String:opt",
                "timeoutMs:Int32:opt",
                "ct:CancellationToken:opt"
            ]),
            ["act"] = (false, true, false, true,
            [
                "windowRef:String:req",
                "elementRef:String:opt",
                "action:String:opt",
                "value:String:opt",
                "toggleState:Nullable`1[Boolean]:opt",
                "scrollHorizontalPercent:Nullable`1[Double]:opt",
                "scrollVerticalPercent:Nullable`1[Double]:opt",
                "expect:String:opt",
                "confirmToken:String:opt",
                "timeoutMs:Int32:opt",
                "idempotencyKey:String:opt",
                "frameId:String:opt",
                "frameX:Nullable`1[Double]:opt",
                "frameY:Nullable`1[Double]:opt",
                "adapter:String:opt",
                "textMode:String:opt",
                "cssSelector:String:opt",
                "targetUrl:String:opt",
                "markId:Nullable`1[Int32]:opt",
                "deliveryMode:String:opt",
                "coordSpace:String:opt",
                "toFrameX:Nullable`1[Double]:opt",
                "toFrameY:Nullable`1[Double]:opt",
                "wheelDelta:Nullable`1[Int32]:opt",
                "wheelDeltaX:Nullable`1[Int32]:opt",
                "dragSteps:Int32:opt",
                "dragDurationMs:Int32:opt",
                "returnAfterImage:String:opt",
                "verifyVisualDelta:Boolean:opt",
                "ct:CancellationToken:opt"
            ]),
            ["launch_managed"] = (false, true, false, true,
            [
                "mode:String:opt",
                "initialUrl:String:opt",
                "allowedOrigins:String[]:opt",
                "allowedHostPatterns:String[]:opt",
                "requireSameOriginAsInitial:Boolean:opt",
                "executablePath:String:opt",
                "preferPipe:Boolean:opt",
                "fallbackToLoopbackPort:Boolean:opt",
                "headless:Boolean:opt",
                "timeoutMs:Int32:opt",
                "sessionId:String:opt",
                "ct:CancellationToken:opt"
            ]),
            ["launch_app"] = (false, true, false, true,
            [
                "target:String:req",
                "arguments:String:opt",
                "workingDirectory:String:opt",
                "waitForWindow:Boolean:opt",
                "windowFilter:String:opt",
                "reuseExisting:Boolean:opt",
                "timeoutMs:Int32:opt",
                "ct:CancellationToken:opt"
            ]),
            ["run_flow"] = (false, true, false, true,
            [
                "windowRef:String:opt",
                "windowFilter:String:opt",
                "stepsJson:String:opt",
                "confirmToken:String:opt",
                "timeoutMs:Int32:opt",
                "returnAfterImage:String:opt",
                "verifyVisualDelta:Boolean:opt",
                "ct:CancellationToken:opt"
            ])
        };

        MethodInfo[] toolMethods = typeof(PhantomWinMcpTools)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() is not null)
            .ToArray();

        Assert.Equal(expectedContracts.Count, toolMethods.Length);

        foreach (MethodInfo method in toolMethods)
        {
            McpServerToolAttribute attr = method.GetCustomAttribute<McpServerToolAttribute>()!;
            Assert.True(attr.Name is not null && expectedContracts.ContainsKey(attr.Name), $"出现未登记的公开 MCP 工具: {attr.Name}");

            var expected = expectedContracts[attr.Name!];
            Assert.Equal(expected.ReadOnly, attr.ReadOnly);
            Assert.Equal(expected.Destructive, attr.Destructive);
            Assert.Equal(expected.Idempotent, attr.Idempotent);
            Assert.Equal(expected.UseStructuredContent, attr.UseStructuredContent);

            string[] actualParams = method.GetParameters()
                .Select(p => $"{p.Name}:{FormatTypeName(p.ParameterType)}:{(p.HasDefaultValue ? "opt" : "req")}")
                .ToArray();

            Assert.Equal(expected.Params, actualParams);
        }
    }

    private static string FormatTypeName(Type t)
    {
        if (!t.IsGenericType)
        {
            return t.Name;
        }

        string genericArgs = string.Join(",", t.GetGenericArguments().Select(FormatTypeName));
        return $"{t.Name}[{genericArgs}]";
    }

    private static readonly Regex BlockCommentRegex = new(@"/\*[\s\S]*?\*/", RegexOptions.Compiled);

    private static string StripSingleLineComments(string content)
    {
        string withoutBlockComments = BlockCommentRegex.Replace(content, string.Empty);
        string[] lines = withoutBlockComments.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                lines[i] = string.Empty;
            }
        }

        return string.Join('\n', lines);
    }

    private static IEnumerable<(string RelativePath, string Content)> EnumerateSrcCSharpFiles()
    {
        string repoRoot = TestRepoLocator.FindRepoRoot();
        string srcRoot = Path.Combine(repoRoot, "src");
        Assert.True(Directory.Exists(srcRoot), $"找不到 src 目录: {srcRoot}");

        foreach (string file in Directory.GetFiles(srcRoot, "*.cs", SearchOption.AllDirectories))
        {
            string normalized = Path.GetRelativePath(srcRoot, file).Replace('\\', '/');
            if (normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            yield return (normalized, File.ReadAllText(file));
        }
    }

    private static Dictionary<string, ProjectSpec> LoadProjects(params string[] directories)
    {
        var result = new Dictionary<string, ProjectSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in directories)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (string csproj in Directory.GetFiles(dir, "*.csproj", SearchOption.AllDirectories))
            {
                string name = Path.GetFileNameWithoutExtension(csproj);
                result[name] = ParseProject(csproj);
            }
        }

        return result;
    }

    private static ProjectSpec ParseProject(string csprojPath)
    {
        XDocument doc = XDocument.Load(csprojPath);
        string name = Path.GetFileNameWithoutExtension(csprojPath);
        string? tfm = doc.Descendants("TargetFramework").FirstOrDefault()?.Value.Trim();
        string? tfms = doc.Descendants("TargetFrameworks").FirstOrDefault()?.Value.Trim();

        string[] projectRefs = doc.Descendants("ProjectReference")
            .Select(e => e.Attribute("Include")?.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => Path.GetFileNameWithoutExtension(v!.Replace('\\', Path.DirectorySeparatorChar)))
            .ToArray();

        string[] packageRefs = doc.Descendants("PackageReference")
            .Select(e => e.Attribute("Include")?.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!.Trim())
            .ToArray();

        return new ProjectSpec(name, tfm ?? string.Empty, tfms ?? string.Empty, projectRefs, packageRefs);
    }

    private static void AssertForbiddenReferences(ProjectSpec spec, string[] forbiddenPrefixes)
    {
        foreach (string projRef in spec.ProjectReferences)
        {
            foreach (string forbidden in forbiddenPrefixes)
            {
                bool matches = forbidden.EndsWith('.')
                    ? projRef.StartsWith(forbidden, StringComparison.OrdinalIgnoreCase)
                    : projRef.Equals(forbidden, StringComparison.OrdinalIgnoreCase);

                Assert.False(matches, $"{spec.Name} 禁止引用 {projRef}");
            }
        }
    }

    private sealed record ProjectSpec(
        string Name,
        string TargetFramework,
        string TargetFrameworks,
        string[] ProjectReferences,
        string[] PackageReferences);
}
