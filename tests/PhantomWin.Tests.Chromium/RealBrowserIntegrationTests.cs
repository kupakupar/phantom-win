using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PhantomWin.Adapters.Chromium.Accessibility;
using PhantomWin.Adapters.Chromium.Cdp;
using PhantomWin.Adapters.Chromium.Geometry;
using PhantomWin.Adapters.Chromium.Launch;
using PhantomWin.Adapters.Chromium.Security;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;
using Xunit;

namespace PhantomWin.Tests.Chromium;

[CollectionDefinition("RealBrowserSequential", DisableParallelization = true)]
public sealed class RealBrowserSequentialCollection
{
}

[Collection("RealBrowserSequential")]
public sealed class RealBrowserIntegrationTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    [Fact]
    [Trait("Category", "MayAffectForeground")]
    public async Task RealEdge_ManagedLaunch_PipeMode_CdpClickAndInputAndZeroOrphans()
    {
        string edgePath = ManagedChromiumLauncher.ResolveExecutablePath(null);
        Assert.True(File.Exists(edgePath), $"未找到本机 Edge: {edgePath}");

        await using var siteServer = new LoopbackTestSiteServer("AllowedSite");
        string tempRoot = CreateTempTestRoot("edge-pipe");
        var tracker = new ManagedBrowserTracker();
        var launcher = new ManagedChromiumLauncher(tracker: tracker);

        var treePids = new HashSet<int>();
        string? profileDir = null;
        int browserPid = 0;

        try
        {
            await using ManagedChromiumSession session = await launcher.LaunchAsync(new ChromiumLaunchOptions
            {
                ExecutablePath = edgePath,
                ProfileRootDirectory = tempRoot,
                InitialUrl = siteServer.HomeUri,
                PreferPipe = true,
                FallbackToLoopbackPort = false,
                ExtraArguments = ["--window-position=140,120", "--window-size=900,660"]
            });

            Assert.Equal(CdpTransportMode.Pipe, session.Metadata.TransportMode);
            Assert.True(session.Metadata.MayAffectForeground);
            Assert.False(session.Metadata.CountsAgainstZeroIntrusion);
            Assert.Contains("--remote-debugging-pipe", session.Metadata.EffectiveArguments);
            Assert.Contains(session.Metadata.EffectiveArguments, a => a.Contains(ManagedChromiumLauncher.OcclusionDisableFeature));

            profileDir = session.Metadata.ProfileDirectory;
            browserPid = session.Metadata.ProcessId;
            treePids.Add(browserPid);
            Assert.True(Directory.Exists(profileDir));
            Assert.True(tracker.IsManagedProcess(browserPid));

            CdpCommandResult version = await session.Client.SendCommandAsync("Browser.getVersion");
            string? product = version.Result.GetProperty("product").GetString();
            Assert.False(string.IsNullOrWhiteSpace(product));

            string pageSessionId = await AttachFirstPageTargetAsync(session.Client, siteServer.HomeUri);
            await session.Client.SendCommandAsync("Page.enable", sessionId: pageSessionId);
            await session.Client.SendCommandAsync("DOM.enable", sessionId: pageSessionId);
            await session.Client.SendCommandAsync("Runtime.enable", sessionId: pageSessionId);

            await CollectChromiumTreePidsAsync(session.Client, treePids);
            await WaitForDomElementAsync(session.Client, pageSessionId, "#btn-submit");

            string initialCount = await EvaluateStringAsync(
                session.Client,
                pageSessionId,
                "document.getElementById('txt-count').textContent");
            Assert.Equal("count:0", initialCount);

            // 使用 CDP DOM 元素中心点真实点击按钮
            CssRect btnRect = await GetElementCssBoundingRectAsync(session.Client, pageSessionId, "#btn-submit");
            await DispatchCssClickAsync(session.Client, pageSessionId, btnRect.Center);

            string afterClickCount = await EvaluateStringAsync(
                session.Client,
                pageSessionId,
                "document.getElementById('txt-count').textContent");
            Assert.Equal("count:1", afterClickCount);

            // 使用 CDP 聚焦并输入中文与 emoji，验证读回一致
            await FocusElementAndInsertTextAsync(session.Client, pageSessionId, "#txt-input", "实机管道测试🚀");
            string inputValue = await EvaluateStringAsync(
                session.Client,
                pageSessionId,
                "document.getElementById('txt-input').value");
            string mirrorText = await EvaluateStringAsync(
                session.Client,
                pageSessionId,
                "document.getElementById('txt-input-mirror').textContent");

            Assert.Equal("实机管道测试🚀", inputValue);
            Assert.Equal("mirror:实机管道测试🚀", mirrorText);
        }
        finally
        {
            await AssertProcessesAndDirectoryCleanedAsync(treePids, profileDir);
            Assert.False(tracker.IsManagedProcess(browserPid));
            DeleteDirectoryIfExists(tempRoot);
        }
    }

    [Fact]
    [Trait("Category", "MayAffectForeground")]
    public async Task RealEdge_ManagedLaunch_LoopbackPortFallback_CdpInteractionAndZeroOrphans()
    {
        string edgePath = ManagedChromiumLauncher.ResolveExecutablePath(null);
        await using var siteServer = new LoopbackTestSiteServer("FallbackSite");
        string tempRoot = CreateTempTestRoot("edge-fallback");
        var tracker = new ManagedBrowserTracker();
        var fallbackBackend = new PipeFailingRealFallbackBackend();
        var launcher = new ManagedChromiumLauncher(fallbackBackend, tracker);

        var treePids = new HashSet<int>();
        string? profileDir = null;
        int browserPid = 0;

        try
        {
            await using ManagedChromiumSession session = await launcher.LaunchAsync(new ChromiumLaunchOptions
            {
                ExecutablePath = edgePath,
                ProfileRootDirectory = tempRoot,
                InitialUrl = siteServer.HomeUri,
                PreferPipe = true,
                FallbackToLoopbackPort = true,
                ExtraArguments = ["--window-position=160,140", "--window-size=900,660"]
            });

            Assert.Equal(1, fallbackBackend.PipeAttempts);
            Assert.Equal(CdpTransportMode.WebSocket, session.Metadata.TransportMode);
            Assert.True(session.Metadata.MayAffectForeground);
            Assert.False(session.Metadata.CountsAgainstZeroIntrusion);
            Assert.NotNull(session.Metadata.LoopbackDebuggerUri);
            Assert.Equal("127.0.0.1", session.Metadata.LoopbackDebuggerUri!.Host);

            profileDir = session.Metadata.ProfileDirectory;
            browserPid = session.Metadata.ProcessId;
            treePids.Add(browserPid);

            CdpCommandResult version = await session.Client.SendCommandAsync("Browser.getVersion");
            Assert.True(version.Result.TryGetProperty("protocolVersion", out _));

            string pageSessionId = await AttachFirstPageTargetAsync(session.Client, siteServer.HomeUri);
            await session.Client.SendCommandAsync("Page.enable", sessionId: pageSessionId);
            await session.Client.SendCommandAsync("DOM.enable", sessionId: pageSessionId);
            await session.Client.SendCommandAsync("Runtime.enable", sessionId: pageSessionId);

            await CollectChromiumTreePidsAsync(session.Client, treePids);
            await WaitForDomElementAsync(session.Client, pageSessionId, "#btn-submit");

            CssRect btnRect = await GetElementCssBoundingRectAsync(session.Client, pageSessionId, "#btn-submit");
            await DispatchCssClickAsync(session.Client, pageSessionId, btnRect.Center);
            Assert.Equal("count:1", await EvaluateStringAsync(
                session.Client,
                pageSessionId,
                "document.getElementById('txt-count').textContent"));

            await FocusElementAndInsertTextAsync(session.Client, pageSessionId, "#txt-input", "回环端口输入");
            Assert.Equal("回环端口输入", await EvaluateStringAsync(
                session.Client,
                pageSessionId,
                "document.getElementById('txt-input').value"));
        }
        finally
        {
            await AssertProcessesAndDirectoryCleanedAsync(treePids, profileDir);
            Assert.False(tracker.IsManagedProcess(browserPid));
            DeleteDirectoryIfExists(tempRoot);
        }
    }

    [Fact]
    [Trait("Category", "MayAffectForeground")]
    public async Task RealEdge_SiteAllowlistGuard_BlocksRealCrossOriginNavigationWithErrNotAuthorized()
    {
        string edgePath = ManagedChromiumLauncher.ResolveExecutablePath(null);
        await using var allowedServer = new LoopbackTestSiteServer("AllowedOrigin");
        await using var blockedServer = new LoopbackTestSiteServer("UntrustedOrigin");
        string tempRoot = CreateTempTestRoot("edge-allowlist");
        var launcher = new ManagedChromiumLauncher();

        var treePids = new HashSet<int>();
        string? profileDir = null;

        try
        {
            await using ManagedChromiumSession session = await launcher.LaunchAsync(new ChromiumLaunchOptions
            {
                ExecutablePath = edgePath,
                ProfileRootDirectory = tempRoot,
                InitialUrl = allowedServer.HomeUri,
                PreferPipe = true,
                FallbackToLoopbackPort = true,
                ExtraArguments = ["--window-position=180,160", "--window-size=880,640"]
            });

            profileDir = session.Metadata.ProfileDirectory;
            treePids.Add(session.Metadata.ProcessId);

            var guard = new SiteAllowlistGuard(new SiteAllowlistPolicy
            {
                RequireSameOriginAsInitial = true,
                Rules = [new SiteAllowlistRule { Origin = allowedServer.Origin }]
            });
            var rejections = new List<SiteNavigationRejection>();
            guard.NavigationRejected += r =>
            {
                lock (rejections)
                {
                    rejections.Add(r);
                }
            };

            using IDisposable attachment = guard.AttachToClient(session.Client);

            string pageSessionId = await AttachFirstPageTargetAsync(session.Client, allowedServer.HomeUri);
            await session.Client.SendCommandAsync("Page.enable", sessionId: pageSessionId);
            await session.Client.SendCommandAsync("Runtime.enable", sessionId: pageSessionId);
            await WaitForDomElementAsync(session.Client, pageSessionId, "#btn-submit");
            await CollectChromiumTreePidsAsync(session.Client, treePids);

            SiteAccessDecision initialRevalidation = await guard.EnsureAuthorizedAndRevalidateAsync(
                session.Client,
                sessionId: pageSessionId);
            Assert.True(initialRevalidation.IsAuthorized, initialRevalidation.Reason);
            Assert.Equal(ErrorCode.None, initialRevalidation.ErrorCode);

            // 1. 同源子页面跳转保持授权
            await session.Client.SendCommandAsync(
                "Page.navigate",
                new { url = allowedServer.SubPageUri.AbsoluteUri },
                sessionId: pageSessionId);
            await WaitUntilAsync(() =>
                guard.LastObservedUrl?.StartsWith(allowedServer.Origin, StringComparison.OrdinalIgnoreCase) == true &&
                guard.LastObservedUrl.EndsWith("/sub", StringComparison.OrdinalIgnoreCase));
            Assert.True(guard.ValidateCurrentTarget().IsAuthorized);

            // 2. 真实触发跨域跳转到未授权 Origin，Page.frameNavigated 立即重判并拒绝
            await session.Client.SendCommandAsync(
                "Page.navigate",
                new { url = blockedServer.HomeUri.AbsoluteUri },
                sessionId: pageSessionId);

            await WaitUntilAsync(() =>
            {
                lock (rejections)
                {
                    return rejections.Count > 0;
                }
            });

            SiteAccessDecision current = guard.ValidateCurrentTarget();
            Assert.False(current.IsAuthorized);
            Assert.Equal(ErrorCode.ERR_NOT_AUTHORIZED, current.ErrorCode);

            SiteAccessDecision revalidated = await guard.EnsureAuthorizedAndRevalidateAsync(
                session.Client,
                sessionId: pageSessionId);
            Assert.False(revalidated.IsAuthorized);
            Assert.Equal(ErrorCode.ERR_NOT_AUTHORIZED, revalidated.ErrorCode);
        }
        finally
        {
            await AssertProcessesAndDirectoryCleanedAsync(treePids, profileDir);
            DeleteDirectoryIfExists(tempRoot);
        }
    }

    [Fact]
    [Trait("Category", "MayAffectForeground")]
    public async Task RealFixtureWebView2_CdpInteraction_FrameCssConsistency_WmGetObjectProbe_AndZeroOrphans()
    {
        string fixtureExe = ResolveFixtureWebView2ExecutablePath();
        Assert.True(File.Exists(fixtureExe), $"未找到 Fixture.WebView2.exe: {fixtureExe}");

        string tempRoot = CreateTempTestRoot("wv2-fixture");
        string readyFile = Path.Combine(tempRoot, "ready.json");
        string stopFile = Path.Combine(tempRoot, "stop.signal");
        string userDataDir = Path.Combine(tempRoot, "wv2-profile");
        int cdpPort = ManagedChromiumLauncher.AllocateLoopbackEphemeralPort();

        var treePids = new HashSet<int>();
        Process? fixtureProc = null;

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = fixtureExe,
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add("--title");
            startInfo.ArgumentList.Add("PhantomWin-WebView2-Wave2");
            startInfo.ArgumentList.Add("--bounds");
            startInfo.ArgumentList.Add("140,120,900,680");
            startInfo.ArgumentList.Add("--ready-file");
            startInfo.ArgumentList.Add(readyFile);
            startInfo.ArgumentList.Add("--stop-file");
            startInfo.ArgumentList.Add(stopFile);
            startInfo.ArgumentList.Add("--cdp-port");
            startInfo.ArgumentList.Add(cdpPort.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add("--user-data-dir");
            startInfo.ArgumentList.Add(userDataDir);

            fixtureProc = Process.Start(startInfo)
                ?? throw new InvalidOperationException("启动 Fixture.WebView2.exe 失败。");
            treePids.Add(fixtureProc.Id);

            WebView2ReadyPayload ready = await WaitForReadyFileAsync(readyFile, fixtureProc);
            Assert.Equal(fixtureProc.Id, ready.Pid);
            Assert.True(WindowIdentityResolver.IsWindowValid(ready.Hwnd));
            Assert.NotNull(ready.ClientSize);
            Assert.True(ready.ClientSize!.Width > 0 && ready.ClientSize.Height > 0);

            Uri pageWsUri = await DiscoverWebView2PageWebSocketAsync(cdpPort, fixtureProc);
            await using CdpPipeClient cdpClient = await CdpPipeClient.ConnectWebSocketAsync(pageWsUri);

            await cdpClient.SendCommandAsync("Page.enable");
            await cdpClient.SendCommandAsync("DOM.enable");
            await cdpClient.SendCommandAsync("Runtime.enable");
            await CollectChromiumTreePidsAsync(cdpClient, treePids);
            await WaitForDomElementAsync(cdpClient, sessionId: null, "#btn-submit");

            // 1. 实机验证 ViewportCssCoordinateConverter 的 FramePx <-> CSS 一致性
            ScreenRect extBounds = WindowIdentityResolver.GetExtendedFrameBounds(ready.Hwnd);
            ScreenPx clientOrigin = WindowIdentityResolver.GetClientOrigin(ready.Hwnd);
            DpiInfo dpiInfo = WindowIdentityResolver.GetDpiInfo(ready.Hwnd);

            var frameGeometry = new FrameGeometry(
                FrameId: "wv2-frame-1",
                WindowRef: new WindowRef("w-wv2"),
                GeometryVersion: 1,
                ExtFrameBounds: extBounds,
                ClientOrigin: clientOrigin,
                ContentSize: new PixelSize(extBounds.Width, extBounds.Height),
                CropOrigin: new FramePx(0, 0),
                Scale: 1.0,
                MonitorDpi: dpiInfo.MonitorDpi,
                SystemDpi: dpiInfo.SystemDpi,
                TargetAwareness: dpiInfo.Awareness);

            CdpCommandResult metricsRes = await cdpClient.SendCommandAsync("Page.getLayoutMetrics");
            double visualScale = 1.0;
            double offsetLeft = 0.0;
            double offsetTop = 0.0;
            if (metricsRes.Result.TryGetProperty("cssVisualViewport", out JsonElement cssViewport))
            {
                if (cssViewport.TryGetProperty("scale", out JsonElement scaleElem))
                {
                    visualScale = scaleElem.GetDouble();
                }

                if (cssViewport.TryGetProperty("offsetX", out JsonElement ox))
                {
                    offsetLeft = ox.GetDouble();
                }

                if (cssViewport.TryGetProperty("offsetY", out JsonElement oy))
                {
                    offsetTop = oy.GetDouble();
                }
            }

            double dpr = await EvaluateDoubleAsync(cdpClient, sessionId: null, "window.devicePixelRatio");
            var viewportMetrics = new ChromiumViewportMetrics(
                DevicePixelRatio: dpr,
                PageZoom: visualScale > 0 ? visualScale : 1.0,
                ViewportClientSize: new PixelSize(ready.ClientSize.Width, ready.ClientSize.Height),
                ViewportOriginInClient: new ClientPx(0, 0),
                VisualViewportOffsetCss: new CssPx(offsetLeft, offsetTop));

            CssRect domBtnRect = await GetElementCssBoundingRectAsync(cdpClient, sessionId: null, "#btn-submit");
            CssPx expectedCssCenter = domBtnRect.Center;

            // 双向往返：CSS -> FramePx -> ClientPx -> FramePx -> CSS，且用反算出的 CSS 坐标真实点击按钮！
            Assert.True(ViewportCssCoordinateConverter.TryCssToFrame(
                expectedCssCenter, frameGeometry, viewportMetrics, out FramePx frameCenter, out ErrorCode toFrameErr));
            Assert.Equal(ErrorCode.None, toFrameErr);

            Assert.True(ViewportCssCoordinateConverter.TryFrameToCss(
                frameCenter, frameGeometry, viewportMetrics, out CssPx roundTripCss, out ErrorCode toCssErr));
            Assert.Equal(ErrorCode.None, toCssErr);

            Assert.True(Math.Abs(roundTripCss.X - expectedCssCenter.X) <= 1.0,
                $"Frame<->CSS X 往返偏差过大: expected={expectedCssCenter.X}, actual={roundTripCss.X}");
            Assert.True(Math.Abs(roundTripCss.Y - expectedCssCenter.Y) <= 1.0,
                $"Frame<->CSS Y 往返偏差过大: expected={expectedCssCenter.Y}, actual={roundTripCss.Y}");

            // 使用经 FramePx 转换回来的 CSS 坐标真实点击 WebView2 按钮，验证物理/帧/CSS 坐标完全对齐
            await DispatchCssClickAsync(cdpClient, sessionId: null, roundTripCss);
            Assert.Equal("count:1", await EvaluateStringAsync(
                cdpClient,
                sessionId: null,
                "document.getElementById('txt-count').textContent"));

            await FocusElementAndInsertTextAsync(cdpClient, sessionId: null, "#txt-input", "WebView2实机文本");
            Assert.Equal("WebView2实机文本", await EvaluateStringAsync(
                cdpClient,
                sessionId: null,
                "document.getElementById('txt-input').value"));

            // 2. 验证 SiteAllowlistGuard 在 WebView2 同源导航时放行、跨域导航时阻断
            string currentWv2Url = await EvaluateStringAsync(cdpClient, sessionId: null, "window.location.href");
            Uri currentUri = new(currentWv2Url);
            string wv2Origin = $"{currentUri.Scheme}://{currentUri.Host}:{currentUri.Port}";

            var guard = new SiteAllowlistGuard(new SiteAllowlistPolicy
            {
                RequireSameOriginAsInitial = true,
                Rules = [new SiteAllowlistRule { Origin = wv2Origin }]
            });
            using IDisposable guardSub = guard.AttachToClient(cdpClient);

            SiteAccessDecision initialAuth = await guard.EnsureAuthorizedAndRevalidateAsync(cdpClient);
            Assert.True(initialAuth.IsAuthorized);

            // 点击页内同源子页导航按钮 -> 导航至 /sub 仍授权
            CssRect navSubRect = await GetElementCssBoundingRectAsync(cdpClient, sessionId: null, "#btn-nav-sub");
            await DispatchCssClickAsync(cdpClient, sessionId: null, navSubRect.Center);
            await WaitUntilAsync(() =>
                guard.LastObservedUrl?.EndsWith("/sub", StringComparison.OrdinalIgnoreCase) == true);
            Assert.True(guard.ValidateCurrentTarget().IsAuthorized);

            // 触发非白名单 URL 导航 -> 立即标记未授权 ERR_NOT_AUTHORIZED
            await cdpClient.SendCommandAsync("Page.navigate", new { url = "https://untrusted.example.invalid/blocked" });
            await WaitUntilAsync(() => !guard.ValidateCurrentTarget().IsAuthorized);
            Assert.Equal(ErrorCode.ERR_NOT_AUTHORIZED, guard.ValidateCurrentTarget().ErrorCode);

            // 3. 实机验证 WmGetObjectProbe：默认关闭、按白名单显式触发并统计耗时、非托管标 UntrustedOccluded
            var probe = new WmGetObjectProbe(new WmGetObjectProbeOptions
            {
                AllowedExeNames = new HashSet<string>(["Fixture.WebView2.exe"], StringComparer.OrdinalIgnoreCase),
                TimeoutMs = 1000
            });
            Assert.False(probe.IsGlobalDefaultEnabled);

            WmGetObjectProbeResult defaultSkipped = probe.ProbeIfAllowlisted(ready.Hwnd, "Fixture.WebView2.exe", explicitOptIn: false);
            Assert.False(defaultSkipped.Triggered);
            Assert.Equal("GlobalDefaultDisabled", defaultSkipped.SkipReason);

            WmGetObjectProbeResult triggered = probe.ProbeIfAllowlisted(ready.Hwnd, "Fixture.WebView2.exe", explicitOptIn: true);
            Assert.True(triggered.Triggered);
            Assert.True(triggered.Succeeded);
            Assert.True(triggered.ElapsedMs >= 0);

            WmGetObjectMetricsSnapshot metrics = probe.GetMetricsSnapshot();
            Assert.Equal(2, metrics.TotalAttempts);
            Assert.Equal(1, metrics.TriggeredCount);
            Assert.Equal(1, metrics.SuccessCount);
            Assert.True(metrics.PerApplication.ContainsKey("Fixture.WebView2.exe"));

            ChromiumFrameTrustAssessment trust = WmGetObjectProbe.AssessFrameTrust(
                WindowFramework.Chromium,
                isManagedBrowser: false,
                WindowVisualState.Visible);
            Assert.Equal(FrameTrust.UntrustedOccluded, trust.FrameTrust);
            Assert.False(trust.CanUseAsSoleVerificationBasis);

            await cdpClient.DisposeAsync();
        }
        finally
        {
            if (fixtureProc is not null)
            {
                await StopFixtureProcessAsync(fixtureProc, stopFile);
                fixtureProc.Dispose();
            }

            await AssertProcessesAndDirectoryCleanedAsync(treePids, profileDir: null);
            if (Directory.Exists(userDataDir))
            {
                Directory.Delete(userDataDir, recursive: true);
            }

            Assert.False(Directory.Exists(userDataDir), $"WebView2 临时 Profile 目录未能无锁删除: {userDataDir}");
            DeleteDirectoryIfExists(tempRoot);
        }
    }

    private static async Task<string> AttachFirstPageTargetAsync(CdpPipeClient client, Uri expectedPrefixUri)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        string? candidateTargetId = null;

        while (DateTimeOffset.UtcNow < deadline)
        {
            CdpCommandResult targetsRes = await client.SendCommandAsync("Target.getTargets");
            if (targetsRes.Result.TryGetProperty("targetInfos", out JsonElement targetInfos) &&
                targetInfos.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in targetInfos.EnumerateArray())
                {
                    string? type = item.TryGetProperty("type", out JsonElement t) ? t.GetString() : null;
                    string? targetId = item.TryGetProperty("targetId", out JsonElement id) ? id.GetString() : null;
                    string? url = item.TryGetProperty("url", out JsonElement u) ? u.GetString() : null;
                    if (!string.Equals(type, "page", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(targetId))
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(url) &&
                        url.StartsWith(expectedPrefixUri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
                    {
                        candidateTargetId = targetId;
                        break;
                    }

                    candidateTargetId ??= targetId;
                }
            }

            if (candidateTargetId is not null)
            {
                break;
            }

            await Task.Delay(50);
        }

        if (candidateTargetId is null)
        {
            CdpCommandResult created = await client.SendCommandAsync(
                "Target.createTarget",
                new { url = expectedPrefixUri.AbsoluteUri });
            candidateTargetId = created.Result.GetProperty("targetId").GetString()
                ?? throw new InvalidOperationException("Target.createTarget 未返回 targetId");
        }

        CdpCommandResult attached = await client.SendCommandAsync(
            "Target.attachToTarget",
            new { targetId = candidateTargetId, flatten = true });

        string sessionId = attached.Result.GetProperty("sessionId").GetString()
            ?? throw new InvalidOperationException("Target.attachToTarget 未返回 sessionId");
        return sessionId;
    }

    private static async Task WaitForDomElementAsync(CdpPipeClient client, string? sessionId, string selector)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                string ready = await EvaluateStringAsync(
                    client,
                    sessionId,
                    $"document.readyState === 'complete' && document.querySelector('{selector}') !== null ? 'yes' : 'no'");
                if (ready == "yes")
                {
                    return;
                }
            }
            catch
            {
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"等待 DOM 元素 '{selector}' 超时。");
    }

    private static async Task<CssRect> GetElementCssBoundingRectAsync(CdpPipeClient client, string? sessionId, string selector)
    {
        string json = await EvaluateStringAsync(
            client,
            sessionId,
            $"(() => {{ const r = document.querySelector('{selector}').getBoundingClientRect(); return JSON.stringify({{ left: r.left, top: r.top, right: r.right, bottom: r.bottom }}); }})()");

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        return new CssRect(
            root.GetProperty("left").GetDouble(),
            root.GetProperty("top").GetDouble(),
            root.GetProperty("right").GetDouble(),
            root.GetProperty("bottom").GetDouble());
    }

    private static async Task DispatchCssClickAsync(CdpPipeClient client, string? sessionId, CssPx point)
    {
        await client.SendCommandAsync(
            "Input.dispatchMouseEvent",
            new { type = "mouseMoved", x = point.X, y = point.Y, button = "none", clickCount = 0 },
            sessionId: sessionId);
        await client.SendCommandAsync(
            "Input.dispatchMouseEvent",
            new { type = "mousePressed", x = point.X, y = point.Y, button = "left", clickCount = 1 },
            sessionId: sessionId);
        await client.SendCommandAsync(
            "Input.dispatchMouseEvent",
            new { type = "mouseReleased", x = point.X, y = point.Y, button = "left", clickCount = 1 },
            sessionId: sessionId);
    }

    private static async Task FocusElementAndInsertTextAsync(CdpPipeClient client, string? sessionId, string selector, string text)
    {
        CdpCommandResult doc = await client.SendCommandAsync("DOM.getDocument", new { depth = 1 }, sessionId: sessionId);
        int rootNodeId = doc.Result.GetProperty("root").GetProperty("nodeId").GetInt32();

        CdpCommandResult query = await client.SendCommandAsync(
            "DOM.querySelector",
            new { nodeId = rootNodeId, selector },
            sessionId: sessionId);
        int nodeId = query.Result.GetProperty("nodeId").GetInt32();
        Assert.True(nodeId > 0, $"DOM.querySelector 未找到 {selector}");

        await client.SendCommandAsync("DOM.focus", new { nodeId }, sessionId: sessionId);
        await client.SendCommandAsync("Input.insertText", new { text }, sessionId: sessionId);
    }

    private static async Task<string> EvaluateStringAsync(CdpPipeClient client, string? sessionId, string expression)
    {
        CdpCommandResult res = await client.SendCommandAsync(
            "Runtime.evaluate",
            new { expression, returnByValue = true },
            sessionId: sessionId);

        if (res.Result.TryGetProperty("result", out JsonElement valObj) &&
            valObj.TryGetProperty("value", out JsonElement valueElem))
        {
            return valueElem.ValueKind == JsonValueKind.String
                ? valueElem.GetString() ?? string.Empty
                : valueElem.ToString();
        }

        return string.Empty;
    }

    private static async Task<double> EvaluateDoubleAsync(CdpPipeClient client, string? sessionId, string expression)
    {
        CdpCommandResult res = await client.SendCommandAsync(
            "Runtime.evaluate",
            new { expression, returnByValue = true },
            sessionId: sessionId);

        return res.Result.GetProperty("result").GetProperty("value").GetDouble();
    }

    private static async Task CollectChromiumTreePidsAsync(CdpPipeClient client, HashSet<int> pids)
    {
        try
        {
            CdpCommandResult info = await client.SendCommandAsync("SystemInfo.getProcessInfo");
            if (info.Result.TryGetProperty("processInfo", out JsonElement list) &&
                list.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in list.EnumerateArray())
                {
                    if (item.TryGetProperty("id", out JsonElement idElem) && idElem.TryGetInt32(out int pid) && pid > 0)
                    {
                        pids.Add(pid);
                    }
                }
            }
        }
        catch
        {
            // 部分精简宿主未实现 SystemInfo.getProcessInfo 时忽略。
        }
    }

    private static async Task<Uri> DiscoverWebView2PageWebSocketAsync(int cdpPort, Process hostProc)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(500) };
        var listUri = new Uri($"http://127.0.0.1:{cdpPort}/json/list");
        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);

        while (DateTimeOffset.UtcNow < deadline)
        {
            Assert.False(hostProc.HasExited, "Fixture.WebView2 在暴露 CDP 调试端点前意外退出。");
            try
            {
                using HttpResponseMessage response = await http.GetAsync(listUri);
                if (response.IsSuccessStatusCode)
                {
                    string json = await response.Content.ReadAsStringAsync();
                    using JsonDocument doc = JsonDocument.Parse(json);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in doc.RootElement.EnumerateArray())
                        {
                            string? type = item.TryGetProperty("type", out JsonElement t) ? t.GetString() : null;
                            string? wsUrl = item.TryGetProperty("webSocketDebuggerUrl", out JsonElement ws) ? ws.GetString() : null;
                            if (string.Equals(type, "page", StringComparison.OrdinalIgnoreCase) &&
                                !string.IsNullOrWhiteSpace(wsUrl) &&
                                Uri.TryCreate(wsUrl, UriKind.Absolute, out Uri? uri))
                            {
                                return uri;
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"等待 WebView2 CDP /json/list (port={cdpPort}) 超时。");
    }

    private static async Task<WebView2ReadyPayload> WaitForReadyFileAsync(string readyFile, Process proc)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            Assert.False(proc.HasExited, $"Fixture.WebView2 提前退出 (exitCode={(proc.HasExited ? proc.ExitCode : -1)})。");
            if (File.Exists(readyFile))
            {
                try
                {
                    string json = await File.ReadAllTextAsync(readyFile, Utf8NoBom);
                    var payload = JsonSerializer.Deserialize<WebView2ReadyPayload>(json, new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });
                    if (payload is not null && payload.Hwnd != 0)
                    {
                        return payload;
                    }
                }
                catch
                {
                }
            }

            await Task.Delay(40);
        }

        throw new TimeoutException($"等待 Fixture.WebView2 ready 文件超时: {readyFile}");
    }

    private static async Task StopFixtureProcessAsync(Process proc, string stopFile)
    {
        try
        {
            if (!proc.HasExited)
            {
                await File.WriteAllTextAsync(stopFile, "stop", Utf8NoBom);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await proc.WaitForExitAsync(cts.Token);
            }
        }
        catch
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(2000);
                }
            }
            catch
            {
            }
        }
    }

    private static async Task AssertProcessesAndDirectoryCleanedAsync(HashSet<int> pids, string? profileDir)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(4);
        while (DateTimeOffset.UtcNow < deadline)
        {
            bool anyAlive = false;
            foreach (int pid in pids)
            {
                if (IsProcessAlive(pid))
                {
                    anyAlive = true;
                    break;
                }
            }

            if (!anyAlive && (string.IsNullOrEmpty(profileDir) || !Directory.Exists(profileDir)))
            {
                return;
            }

            await Task.Delay(50);
        }

        foreach (int pid in pids)
        {
            Assert.False(IsProcessAlive(pid), $"检测到残留托管浏览器/夹具子进程 PID={pid}");
        }

        if (!string.IsNullOrEmpty(profileDir))
        {
            Assert.False(Directory.Exists(profileDir), $"临时 Profile 目录未被清理: {profileDir}");
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using Process proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static string ResolveFixtureWebView2ExecutablePath()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        string[] configs = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? ["Release", "Debug"]
            : ["Debug", "Release"];

        while (dir is not null)
        {
            string fixtureRoot = Path.Combine(dir.FullName, "tests", "Fixtures", "Fixture.WebView2");
            if (Directory.Exists(fixtureRoot))
            {
                foreach (string config in configs)
                {
                    string[] candidates =
                    [
                        Path.Combine(fixtureRoot, "bin", config, "net10.0-windows10.0.26100.0", "Fixture.WebView2.exe"),
                        Path.Combine(fixtureRoot, "bin", "x64", config, "net10.0-windows10.0.26100.0", "Fixture.WebView2.exe")
                    ];

                    foreach (string candidate in candidates)
                    {
                        if (File.Exists(candidate))
                        {
                            return candidate;
                        }
                    }
                }
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException("无法定位 Fixture.WebView2.exe。");
    }

    private static string CreateTempTestRoot(string tag)
    {
        string path = Path.Combine(Path.GetTempPath(), $"PhantomWin.M3.{tag}.{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectoryIfExists(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return;
        }

        for (int i = 0; i < 10; i++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch
            {
                Thread.Sleep(40);
            }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.True(predicate(), "等待实机浏览器导航事件状态更新超时。");
    }

    private sealed class PipeFailingRealFallbackBackend : IChromiumProcessBackend
    {
        private readonly Win32ChromiumProcessBackend _inner = new();

        public int PipeAttempts { get; private set; }

        public bool SupportsDynamicZeroPort => _inner.SupportsDynamicZeroPort;

        public Task<LaunchedProcessHandle> StartWithPipeAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            CancellationToken ct)
        {
            PipeAttempts++;
            throw new InvalidOperationException("Simulated pipe failure to exercise real Edge port fallback.");
        }

        public Task<LaunchedProcessHandle> StartWithLoopbackPortAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            int loopbackPort,
            TimeSpan handshakeTimeout,
            CancellationToken ct) =>
            _inner.StartWithLoopbackPortAsync(
                executablePath,
                arguments,
                loopbackPort,
                handshakeTimeout,
                ct);

        public Task<LaunchedProcessHandle> StartWithLoopbackPortAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            int loopbackPort,
            TimeSpan handshakeTimeout,
            string? expectedPhysicalExecutablePath,
            string? expectedSha256,
            bool requireStandardInstallLocation,
            CancellationToken ct) =>
            _inner.StartWithLoopbackPortAsync(
                executablePath,
                arguments,
                loopbackPort,
                handshakeTimeout,
                expectedPhysicalExecutablePath,
                expectedSha256,
                requireStandardInstallLocation,
                ct);
    }

    private sealed record ReadySizeDto(int Width, int Height);

    private sealed record WebView2ReadyPayload(
        int Pid,
        long Hwnd,
        string Title,
        ReadySizeDto? ClientSize);

    private sealed class LoopbackTestSiteServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly string _siteName;

        public LoopbackTestSiteServer(string siteName)
        {
            _siteName = siteName;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Origin = $"http://127.0.0.1:{Port}";
            HomeUri = new Uri($"{Origin}/");
            SubPageUri = new Uri($"{Origin}/sub");
            _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        public int Port { get; }
        public string Origin { get; }
        public Uri HomeUri { get; }
        public Uri SubPageUri { get; }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient? client = null;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(ct);
                    _ = ServeClientAsync(client, ct);
                }
                catch (OperationCanceledException)
                {
                    client?.Dispose();
                    break;
                }
                catch
                {
                    client?.Dispose();
                }
            }
        }

        private async Task ServeClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                try
                {
                    using NetworkStream stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, leaveOpen: true);

                    string? requestLine = await reader.ReadLineAsync(ct);
                    if (string.IsNullOrWhiteSpace(requestLine))
                    {
                        return;
                    }

                    string? line;
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync(ct)))
                    {
                    }

                    string path = "/";
                    string[] parts = requestLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2)
                    {
                        path = parts[1];
                    }

                    string body = path.StartsWith("/sub", StringComparison.OrdinalIgnoreCase)
                        ? $$"""<!DOCTYPE html><html><head><meta charset="utf-8"><title>{{_siteName}} Sub</title></head><body><h1 id="sub-title">{{_siteName}} Sub</h1></body></html>"""
                        : $$"""
<!DOCTYPE html>
<html>
<head><meta charset="utf-8"><title>{{_siteName}}</title></head>
<body>
  <button id="btn-submit" type="button">提交</button>
  <span id="txt-count">count:0</span>
  <input id="txt-input" type="text" />
  <span id="txt-input-mirror"></span>
  <script>
    let c = 0;
    document.getElementById('btn-submit').addEventListener('click', () => {
      c += 1;
      document.getElementById('txt-count').textContent = 'count:' + c;
    });
    const input = document.getElementById('txt-input');
    input.addEventListener('input', () => {
      document.getElementById('txt-input-mirror').textContent = 'mirror:' + input.value;
    });
  </script>
</body>
</html>
""";

                    byte[] bodyBytes = Utf8NoBom.GetBytes(body);
                    string header =
                        "HTTP/1.1 200 OK\r\n" +
                        "Content-Type: text/html; charset=utf-8\r\n" +
                        $"Content-Length: {bodyBytes.Length}\r\n" +
                        "Cache-Control: no-store\r\n" +
                        "Connection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
                    await stream.WriteAsync(bodyBytes, ct);
                    await stream.FlushAsync(ct);
                }
                catch
                {
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            try
            {
                _listener.Stop();
            }
            catch
            {
            }

            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromMilliseconds(500));
            }
            catch
            {
            }

            _cts.Dispose();
        }
    }
}
