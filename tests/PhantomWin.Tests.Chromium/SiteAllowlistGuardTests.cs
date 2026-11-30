using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using PhantomWin.Adapters.Chromium.Cdp;
using PhantomWin.Adapters.Chromium.Security;
using PhantomWin.Contracts.Errors;
using Xunit;

namespace PhantomWin.Tests.Chromium;

public sealed class SiteAllowlistGuardTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    [Fact]
    public void EmptyPolicy_DeniesAllUrlsWithErrNotAuthorized()
    {
        var guard = new SiteAllowlistGuard(new SiteAllowlistPolicy());

        SiteAccessDecision urlDecision = guard.EvaluateUrl("https://app.example.com/dashboard");
        Assert.False(urlDecision.IsAuthorized);
        Assert.Equal(ErrorCode.ERR_NOT_AUTHORIZED, urlDecision.ErrorCode);

        SiteAccessDecision stateDecision = guard.ValidateCurrentTarget();
        Assert.False(stateDecision.IsAuthorized);
        Assert.Equal(ErrorCode.ERR_NOT_AUTHORIZED, stateDecision.ErrorCode);
    }

    [Fact]
    public void OriginAndWildcardHostRules_EnforceStrictMatchingAndRejectSpoofs()
    {
        var guard = new SiteAllowlistGuard(new SiteAllowlistPolicy
        {
            Rules =
            [
                new SiteAllowlistRule { Origin = "https://portal.example.com:443" },
                new SiteAllowlistRule { HostPattern = "*.internal.corp", AllowedSchemes = ["https"] },
                new SiteAllowlistRule { Origin = "http://127.0.0.1:8080" }
            ]
        });

        Assert.True(guard.EvaluateUrl("https://portal.example.com/orders?id=1").IsAuthorized);
        Assert.True(guard.EvaluateUrl("https://portal.example.com:443/orders").IsAuthorized);
        Assert.True(guard.EvaluateUrl("https://admin.internal.corp/users").IsAuthorized);
        Assert.True(guard.EvaluateUrl("https://v2.admin.internal.corp/").IsAuthorized);
        Assert.True(guard.EvaluateUrl("http://127.0.0.1:8080/index.html").IsAuthorized);

        // 端口、协议、父域、伪造子域、userinfo @ 欺骗、危险 scheme、about:blank 全部拦截
        AssertDenied(guard.EvaluateUrl("http://portal.example.com/orders"));
        AssertDenied(guard.EvaluateUrl("https://portal.example.com:8443/orders"));
        AssertDenied(guard.EvaluateUrl("https://internal.corp/users"));
        AssertDenied(guard.EvaluateUrl("https://evilinternal.corp/users"));
        AssertDenied(guard.EvaluateUrl("http://admin.internal.corp/users"));
        AssertDenied(guard.EvaluateUrl("https://portal.example.com@evil.com/phish"));
        AssertDenied(guard.EvaluateUrl("http://127.0.0.1:8081/index.html"));
        AssertDenied(guard.EvaluateUrl("javascript:alert(1)"));
        AssertDenied(guard.EvaluateUrl("data:text/html,<h1>x</h1>"));
        AssertDenied(guard.EvaluateUrl("file:///C:/Windows/win.ini"));
        AssertDenied(guard.EvaluateUrl("about:blank"));
    }

    [Fact]
    public async Task CdpNavigationEvents_ReevaluateOnEveryNavigationAndBlockCrossOriginOrUnlistedRedirects()
    {
        using var toTargetServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var fromTargetServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var targetRead = new AnonymousPipeClientStream(PipeDirection.In, toTargetServer.ClientSafePipeHandle);
        using var targetWrite = new AnonymousPipeClientStream(PipeDirection.Out, fromTargetServer.ClientSafePipeHandle);

        await using var client = CdpPipeClient.FromPipeStreams(fromTargetServer, toTargetServer);
        var guard = new SiteAllowlistGuard(new SiteAllowlistPolicy
        {
            RequireSameOriginAsInitial = true,
            Rules =
            [
                new SiteAllowlistRule { Origin = "http://127.0.0.1:5000" },
                new SiteAllowlistRule { Origin = "https://other-allowed.example.com" }
            ]
        });

        var rejections = new List<SiteNavigationRejection>();
        guard.NavigationRejected += r => rejections.Add(r);
        using IDisposable attachment = guard.AttachToClient(client);

        // 1. 推送合法初始导航 + 同源 SPA pushState
        await SendNullFrameAsync(targetWrite, """{"method":"Page.frameNavigated","params":{"frame":{"id":"F1","url":"http://127.0.0.1:5000/home"}}}""");
        await WaitUntilAsync(() => guard.LastObservedUrl == "http://127.0.0.1:5000/home");
        Assert.True(guard.ValidateCurrentTarget().IsAuthorized);
        Assert.Equal("http://127.0.0.1:5000", guard.InitialAuthorizedOrigin);

        await SendNullFrameAsync(targetWrite, """{"method":"Page.navigatedWithinDocument","params":{"frameId":"F1","url":"http://127.0.0.1:5000/spa-step2"}}""");
        await WaitUntilAsync(() => guard.LastObservedUrl == "http://127.0.0.1:5000/spa-step2");
        Assert.True(guard.ValidateCurrentTarget().IsAuthorized);

        // 2. 即使目标在另一白名单域，但因为启用了 RequireSameOriginAsInitial，跨域跳转仍应被立刻阻断并返回 ERR_NOT_AUTHORIZED
        await SendNullFrameAsync(targetWrite, """{"method":"Page.frameNavigated","params":{"frame":{"id":"F1","url":"https://other-allowed.example.com/cross"}}}""");
        await WaitUntilAsync(() => rejections.Count >= 1);

        SiteAccessDecision afterCrossOrigin = guard.ValidateCurrentTarget();
        Assert.False(afterCrossOrigin.IsAuthorized);
        Assert.Equal(ErrorCode.ERR_NOT_AUTHORIZED, afterCrossOrigin.ErrorCode);

        // 3. 跳转到非白名单外部站点同样阻断
        await SendNullFrameAsync(targetWrite, """{"method":"Target.targetInfoChanged","params":{"targetInfo":{"targetId":"T1","type":"page","url":"https://untrusted.evil.invalid/steal"}}}""");
        await WaitUntilAsync(() => rejections.Count >= 2);
        Assert.Equal(ErrorCode.ERR_NOT_AUTHORIZED, guard.ValidateCurrentTarget("target:T1").ErrorCode);
    }

    [Fact]
    public async Task EnsureAuthorizedAndRevalidateAsync_QueriesFrameTreeAndRejectsUnauthorizedDrift()
    {
        using var toTargetServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var fromTargetServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var targetRead = new AnonymousPipeClientStream(PipeDirection.In, toTargetServer.ClientSafePipeHandle);
        using var targetWrite = new AnonymousPipeClientStream(PipeDirection.Out, fromTargetServer.ClientSafePipeHandle);

        await using var client = CdpPipeClient.FromPipeStreams(fromTargetServer, toTargetServer);
        var guard = new SiteAllowlistGuard(new SiteAllowlistPolicy
        {
            Rules = [new SiteAllowlistRule { Origin = "http://127.0.0.1:5100" }]
        });

        using IDisposable attachment = guard.AttachToClient(client);
        guard.RecordNavigation("init", "F-main", "http://127.0.0.1:5100/start");
        Assert.True(guard.ValidateCurrentTarget().IsAuthorized);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task serverTask = Task.Run(async () =>
        {
            string cmd = await ReadNextNullFrameAsync(targetRead, cts.Token);
            long id = JsonDocument.Parse(cmd).RootElement.GetProperty("id").GetInt64();
            string resp = JsonSerializer.Serialize(new
            {
                id,
                result = new
                {
                    frameTree = new
                    {
                        frame = new
                        {
                            id = "F-main",
                            url = "https://evil-redirect.example/login"
                        }
                    }
                }
            });
            await SendNullFrameAsync(targetWrite, resp);
        }, cts.Token);

        SiteAccessDecision revalidated = await guard.EnsureAuthorizedAndRevalidateAsync(client, ct: cts.Token);
        await serverTask;

        Assert.False(revalidated.IsAuthorized);
        Assert.Equal(ErrorCode.ERR_NOT_AUTHORIZED, revalidated.ErrorCode);
        Assert.Equal(ErrorCode.ERR_NOT_AUTHORIZED, guard.ValidateCurrentTarget().ErrorCode);
    }

    [Fact]
    public async Task EnsureAuthorizedAndRevalidateAsync_RejectsUnauthorizedOrUnanchoredChildFrames_AndAllowsSameOriginAboutBlank()
    {
        using var toTargetServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var fromTargetServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var targetRead = new AnonymousPipeClientStream(PipeDirection.In, toTargetServer.ClientSafePipeHandle);
        using var targetWrite = new AnonymousPipeClientStream(PipeDirection.Out, fromTargetServer.ClientSafePipeHandle);

        await using var client = CdpPipeClient.FromPipeStreams(fromTargetServer, toTargetServer);
        var guard = new SiteAllowlistGuard(new SiteAllowlistPolicy
        {
            Rules = [new SiteAllowlistRule { Origin = "http://127.0.0.1:8080" }]
        });
        using IDisposable attachment = guard.AttachToClient(client);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task serverTask = Task.Run(async () =>
        {
            // 第 1 轮：同源 securityOrigin 的 about:blank 子帧应当允许
            string req1Json = await ReadNextNullFrameAsync(targetRead, cts.Token);
            using JsonDocument req1 = JsonDocument.Parse(req1Json);
            await SendNullFrameAsync(targetWrite, JsonSerializer.Serialize(new
            {
                id = req1.RootElement.GetProperty("id").GetInt32(),
                result = new
                {
                    frameTree = new
                    {
                        frame = new { id = "main-1", url = "http://127.0.0.1:8080/index.html" },
                        childFrames = new object[]
                        {
                            new
                            {
                                frame = new
                                {
                                    id = "child-same",
                                    url = "about:blank",
                                    securityOrigin = "http://127.0.0.1:8080"
                                }
                            }
                        }
                    }
                }
            }));

            // 第 2 轮：sandboxed about:srcdoc (securityOrigin == "null") 必须按 fail-closed 拦截
            string req2Json = await ReadNextNullFrameAsync(targetRead, cts.Token);
            using JsonDocument req2 = JsonDocument.Parse(req2Json);
            await SendNullFrameAsync(targetWrite, JsonSerializer.Serialize(new
            {
                id = req2.RootElement.GetProperty("id").GetInt32(),
                result = new
                {
                    frameTree = new
                    {
                        frame = new { id = "main-1", url = "http://127.0.0.1:8080/index.html" },
                        childFrames = new object[]
                        {
                            new
                            {
                                frame = new
                                {
                                    id = "child-sandbox",
                                    url = "about:srcdoc",
                                    securityOrigin = "null"
                                }
                            }
                        }
                    }
                }
            }));
        }, cts.Token);

        SiteAccessDecision sameOriginChild = await guard.EnsureAuthorizedAndRevalidateAsync(client, ct: cts.Token);
        Assert.True(sameOriginChild.IsAuthorized);
        Assert.True(guard.ValidateCurrentTarget().IsAuthorized);

        SiteAccessDecision sandboxSrcdocChild = await guard.EnsureAuthorizedAndRevalidateAsync(client, ct: cts.Token);
        await serverTask;
        Assert.False(sandboxSrcdocChild.IsAuthorized);
        Assert.Equal(ErrorCode.ERR_NOT_AUTHORIZED, sandboxSrcdocChild.ErrorCode);
        Assert.False(guard.ValidateCurrentTarget().IsAuthorized);
        Assert.Equal(ErrorCode.ERR_NOT_AUTHORIZED, guard.ValidateCurrentTarget().ErrorCode);
    }

    [Fact]
    public async Task AllowAboutBlankStartup_OnlyAllowsInitialBlankMainFrame_NeverBlankChildFramesOrPostNavigationBlank()
    {
        using var toTargetServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var fromTargetServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var targetRead = new AnonymousPipeClientStream(PipeDirection.In, toTargetServer.ClientSafePipeHandle);
        using var targetWrite = new AnonymousPipeClientStream(PipeDirection.Out, fromTargetServer.ClientSafePipeHandle);

        await using var client = CdpPipeClient.FromPipeStreams(fromTargetServer, toTargetServer);
        var guard = new SiteAllowlistGuard(new SiteAllowlistPolicy
        {
            AllowAboutBlank = true,
            Rules = [new SiteAllowlistRule { Origin = "http://127.0.0.1:8080" }]
        });

        // 1. 仅启动阶段首个空白主帧允许 about:blank
        Assert.True(guard.RecordNavigation("Page.frameNavigated", "main-1", "about:blank", isPrimaryFrame: true).IsAuthorized);
        // EvaluateUrl 直接用于导航/iframe URL 校验时严禁被 AllowAboutBlank 放行
        AssertDenied(guard.EvaluateUrl("about:blank"));

        // 2. 启动空白页内若挂入未知 securityOrigin 的 about:blank 子帧，必须立即拒收 ERR_NOT_AUTHORIZED
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task serverTask = Task.Run(async () =>
        {
            string reqJson = await ReadNextNullFrameAsync(targetRead, cts.Token);
            using JsonDocument req = JsonDocument.Parse(reqJson);
            await SendNullFrameAsync(targetWrite, JsonSerializer.Serialize(new
            {
                id = req.RootElement.GetProperty("id").GetInt32(),
                result = new
                {
                    frameTree = new
                    {
                        frame = new { id = "main-1", url = "about:blank" },
                        childFrames = new object[]
                        {
                            new
                            {
                                frame = new
                                {
                                    id = "child-blank-no-origin",
                                    url = "about:blank"
                                }
                            }
                        }
                    }
                }
            }));
        }, cts.Token);

        SiteAccessDecision blankChildDecision = await guard.EnsureAuthorizedAndRevalidateAsync(client, ct: cts.Token);
        await serverTask;
        AssertDenied(blankChildDecision);

        // 3. 主帧导航到白名单真页面后，后续再跳转回 about:blank 必须拒绝
        var postNavGuard = new SiteAllowlistGuard(new SiteAllowlistPolicy
        {
            AllowAboutBlank = true,
            Rules = [new SiteAllowlistRule { Origin = "http://127.0.0.1:8080" }]
        });
        Assert.True(postNavGuard.RecordNavigation("Page.frameNavigated", "main-1", "about:blank", isPrimaryFrame: true).IsAuthorized);
        Assert.True(postNavGuard.RecordNavigation("Page.frameNavigated", "main-1", "http://127.0.0.1:8080/app", isPrimaryFrame: true).IsAuthorized);
        AssertDenied(postNavGuard.RecordNavigation("Page.frameNavigated", "main-1", "about:blank", isPrimaryFrame: true));

        // 4. Round-5 (R4-P1-06): 即使主帧导航被拒绝（如非白名单 URL），也不得回退重获启动 about:blank 豁免
        var afterDeniedGuard = new SiteAllowlistGuard(new SiteAllowlistPolicy
        {
            AllowAboutBlank = true,
            Rules = [new SiteAllowlistRule { Origin = "http://127.0.0.1:8080" }]
        });
        Assert.True(afterDeniedGuard.RecordNavigation("Page.frameNavigated", "main-1", "about:blank", isPrimaryFrame: true).IsAuthorized);
        AssertDenied(afterDeniedGuard.RecordNavigation("Page.frameNavigated", "main-1", "https://evil.example/steal", isPrimaryFrame: true));
        AssertDenied(afterDeniedGuard.RecordNavigation("Page.frameNavigated", "main-1", "about:blank", isPrimaryFrame: true));

        // 5. Round-5 (R4-P1-06): file:// 等无 Host/Origin 协议一旦导航成功同样永久关闭启动空白豁免，且次要 Target 隔离不享空白豁免
        var fileGuard = new SiteAllowlistGuard(new SiteAllowlistPolicy
        {
            AllowAboutBlank = true,
            Rules = [new SiteAllowlistRule { Origin = null, HostPattern = "*", AllowedSchemes = ["file"] }]
        });
        fileGuard.SetBoundPrimaryTarget("target-1");
        Assert.True(fileGuard.RecordNavigation("Page.frameNavigated", "target-1", "about:blank", isPrimaryFrame: true).IsAuthorized);

        string secondaryEvtJson = """{"targetInfo":{"type":"page","targetId":"target-2","url":"about:blank"}}""";
        using JsonDocument secondaryDoc = JsonDocument.Parse(secondaryEvtJson);
        Assert.Equal("target-2", secondaryDoc.RootElement.GetProperty("targetInfo").GetProperty("targetId").GetString());
        AssertDenied(fileGuard.RecordNavigation("Target.targetInfoChanged", "target:target-2", "about:blank", isPrimaryFrame: false));

        Assert.True(fileGuard.RecordNavigation("Page.frameNavigated", "target-1", "file:///C:/safe/app.html", isPrimaryFrame: true).IsAuthorized);
        AssertDenied(fileGuard.RecordNavigation("Page.frameNavigated", "target-1", "about:blank", isPrimaryFrame: true));
    }

    [Fact]
    public async Task EnsureAuthorizedDocumentAsync_DoesNotOverwriteNewerRejection_WithStaleFrameTree()
    {
        using var toTargetServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var fromTargetServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var targetRead = new AnonymousPipeClientStream(PipeDirection.In, toTargetServer.ClientSafePipeHandle);
        using var targetWrite = new AnonymousPipeClientStream(PipeDirection.Out, fromTargetServer.ClientSafePipeHandle);

        await using var client = CdpPipeClient.FromPipeStreams(fromTargetServer, toTargetServer);
        var guard = new SiteAllowlistGuard(new SiteAllowlistPolicy
        {
            Rules = [new SiteAllowlistRule { Origin = "http://127.0.0.1:8080" }]
        });
        guard.SetBoundPrimaryTarget("main-1");
        Assert.True(guard.RecordNavigation("Page.frameNavigated", "main-1", "http://127.0.0.1:8080/index.html", isPrimaryFrame: true).IsAuthorized);
        using IDisposable sub = guard.AttachToClient(client);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task serverTask = Task.Run(async () =>
        {
            string reqJson = await ReadNextNullFrameAsync(targetRead, cts.Token);
            using JsonDocument req = JsonDocument.Parse(reqJson);

            // 在 Page.getFrameTree 返回旧允许快照之前，先投递一条跳往非法站点的实时导航事件
            await SendNullFrameAsync(targetWrite, JsonSerializer.Serialize(new
            {
                method = "Page.frameNavigated",
                @params = new
                {
                    frame = new { id = "main-1", url = "https://evil.example/phish" }
                }
            }));
            await Task.Delay(25, cts.Token);

            await SendNullFrameAsync(targetWrite, JsonSerializer.Serialize(new
            {
                id = req.RootElement.GetProperty("id").GetInt32(),
                result = new
                {
                    frameTree = new
                    {
                        frame = new { id = "main-1", url = "http://127.0.0.1:8080/index.html" },
                        childFrames = Array.Empty<object>()
                    }
                }
            }));
        }, cts.Token);

        AuthorizedDocumentContext ctx = await guard.EnsureAuthorizedDocumentAsync(client, ct: cts.Token);
        await serverTask;
        AssertDenied(ctx.Decision);
        AssertDenied(guard.ValidateCurrentTarget());
    }

    [Fact]
    public async Task SecondaryTargetNeverLocksInitialOrigin_And_FrameDetachedClearsOldChildRejection()
    {
        using var toTargetServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var fromTargetServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var targetRead = new AnonymousPipeClientStream(PipeDirection.In, toTargetServer.ClientSafePipeHandle);
        using var targetWrite = new AnonymousPipeClientStream(PipeDirection.Out, fromTargetServer.ClientSafePipeHandle);

        await using var client = CdpPipeClient.FromPipeStreams(fromTargetServer, toTargetServer);
        var guard = new SiteAllowlistGuard(new SiteAllowlistPolicy
        {
            RequireSameOriginAsInitial = true,
            Rules = [new SiteAllowlistRule { HostPattern = "*.example", AllowedSchemes = ["https"] }]
        });
        guard.SetBoundPrimaryTarget("primary-1");

        // Codex P2-06: 非主帧 Target 绝不可抢占锁定 _initialAuthorizedOrigin
        Assert.True(guard.RecordNavigation("Target.targetCreated", "target:popup-1", "https://other.example/ad", isPrimaryFrame: false).IsAuthorized);
        Assert.Null(guard.InitialAuthorizedOrigin);
        Assert.True(guard.RecordNavigation("Page.frameNavigated", "primary-1", "https://app.example/home", isPrimaryFrame: true).IsAuthorized);
        Assert.Equal("https://app.example", guard.InitialAuthorizedOrigin);

        // Codex P2-07: Page.frameDetached 及 getFrameTree 子帧修剪可清理已卸载子帧的旧拒绝记录
        using IDisposable sub = guard.AttachToClient(client);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task serverTask = Task.Run(async () =>
        {
            string reqJson = await ReadNextNullFrameAsync(targetRead, cts.Token);
            using JsonDocument req = JsonDocument.Parse(reqJson);
            await SendNullFrameAsync(targetWrite, JsonSerializer.Serialize(new
            {
                id = req.RootElement.GetProperty("id").GetInt32(),
                result = new
                {
                    frameTree = new
                    {
                        frame = new { id = "primary-1", url = "https://app.example/home" },
                        childFrames = Array.Empty<object>()
                    }
                }
            }));
        }, cts.Token);

        AssertDenied(guard.RecordNavigation("Page.frameNavigated", "child-temp", "https://evil.invalid/bad", isPrimaryFrame: false));
        AssertDenied(guard.ValidateCurrentTarget());

        // 主动重判时 child-temp 已不在 frameTree 中，旧子帧拒绝状态应被安全清理
        SiteAccessDecision recovered = await guard.EnsureAuthorizedAndRevalidateAsync(client, ct: cts.Token);
        await serverTask;
        Assert.True(recovered.IsAuthorized);
        Assert.True(guard.ValidateCurrentTarget().IsAuthorized);
    }

    [Fact]
    public async Task Round7_UserInfoChildFrameAndUnboundSecondaryTarget_EnforceFailClosedAllowlist()
    {
        // 1. Round-7 (R6-P1-4): URL 内含 userinfo（如 https://evil@127.0.0.1:8080/c.html）无论单 URL、事件还是 getFrameTree 子帧快照都必须一律拦截
        var rulePolicy = new SiteAllowlistPolicy
        {
            RequireSameOriginAsInitial = true,
            Rules =
            [
                new SiteAllowlistRule { Origin = "http://127.0.0.1:8080" },
                new SiteAllowlistRule { Origin = "https://127.0.0.1:8080" }
            ]
        };

        var evalGuard = new SiteAllowlistGuard(rulePolicy);
        AssertDenied(evalGuard.EvaluateUrl("https://evil@127.0.0.1:8080/c.html"));
        Assert.True(evalGuard.RecordNavigation("Page.frameNavigated", "main-1", "http://127.0.0.1:8080/index.html", isPrimaryFrame: true).IsAuthorized);
        AssertDenied(evalGuard.RecordNavigation("Page.frameNavigated", "child-ui", "https://evil@127.0.0.1:8080/c.html", isPrimaryFrame: false));
        AssertDenied(evalGuard.ValidateCurrentTarget());

        // 2. 通过 Page.getFrameTree 快照路径注入 userinfo 子帧，同时验证 PrimaryLoaderId 提取与拦截
        {
            using var toTargetServer = new AnonymousPipeServerStream(PipeDirection.Out);
            using var fromTargetServer = new AnonymousPipeServerStream(PipeDirection.In);
            using var targetRead = new AnonymousPipeClientStream(PipeDirection.In, toTargetServer.ClientSafePipeHandle);
            using var targetWrite = new AnonymousPipeClientStream(PipeDirection.Out, fromTargetServer.ClientSafePipeHandle);

            await using var client = CdpPipeClient.FromPipeStreams(fromTargetServer, toTargetServer);
            var snapshotGuard = new SiteAllowlistGuard(rulePolicy);
            snapshotGuard.SetBoundPrimaryTarget("main-1");
            using IDisposable sub = snapshotGuard.AttachToClient(client);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            Task serverTask = Task.Run(async () =>
            {
                string reqJson = await ReadNextNullFrameAsync(targetRead, cts.Token);
                using JsonDocument req = JsonDocument.Parse(reqJson);
                await SendNullFrameAsync(targetWrite, JsonSerializer.Serialize(new
                {
                    id = req.RootElement.GetProperty("id").GetInt32(),
                    result = new
                    {
                        frameTree = new
                        {
                            frame = new { id = "main-1", loaderId = "loader-main-r7", url = "http://127.0.0.1:8080/index.html" },
                            childFrames = new[]
                            {
                                new
                                {
                                    frame = new { id = "child-snap-ui", loaderId = "loader-child-r7", url = "https://evil@127.0.0.1:8080/c.html" },
                                    childFrames = Array.Empty<object>()
                                }
                            }
                        }
                    }
                }));
            }, cts.Token);

            AuthorizedDocumentContext docCtx = await snapshotGuard.EnsureAuthorizedDocumentAsync(client, ct: cts.Token);
            await serverTask;
            AssertDenied(docCtx.Decision);
            AssertDenied(snapshotGuard.ValidateCurrentTarget());
            Assert.Equal("loader-main-r7", docCtx.PrimaryLoaderId);
        }

        // 3. Round-7 (Codex P2-7): 尚未调用 SetBoundPrimaryTarget 前收到的非主 Target.targetInfoChanged 绝不可锁定 InitialAuthorizedOrigin
        {
            using var toTargetServer = new AnonymousPipeServerStream(PipeDirection.Out);
            using var fromTargetServer = new AnonymousPipeServerStream(PipeDirection.In);
            using var targetRead = new AnonymousPipeClientStream(PipeDirection.In, toTargetServer.ClientSafePipeHandle);
            using var targetWrite = new AnonymousPipeClientStream(PipeDirection.Out, fromTargetServer.ClientSafePipeHandle);

            await using var client = CdpPipeClient.FromPipeStreams(fromTargetServer, toTargetServer);
            var raceGuard = new SiteAllowlistGuard(new SiteAllowlistPolicy
            {
                RequireSameOriginAsInitial = true,
                Rules = [new SiteAllowlistRule { HostPattern = "*.example", AllowedSchemes = ["https"] }]
            });

            using IDisposable sub = raceGuard.AttachToClient(client);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            await SendNullFrameAsync(targetWrite, JsonSerializer.Serialize(new
            {
                method = "Target.targetInfoChanged",
                @params = new
                {
                    targetInfo = new { targetId = "popup-unbound", type = "page", url = "https://other.example/ad" }
                }
            }));

            Task serverTask = Task.Run(async () =>
            {
                string reqJson = await ReadNextNullFrameAsync(targetRead, cts.Token);
                using JsonDocument req = JsonDocument.Parse(reqJson);
                await SendNullFrameAsync(targetWrite, JsonSerializer.Serialize(new
                {
                    id = req.RootElement.GetProperty("id").GetInt32(),
                    result = new
                    {
                        frameTree = new
                        {
                            frame = new { id = "primary-r7", loaderId = "loader-primary-r7", url = "https://app.example/home" },
                            childFrames = Array.Empty<object>()
                        }
                    }
                }));
            }, cts.Token);

            await Task.Delay(30, cts.Token);
            Assert.Null(raceGuard.InitialAuthorizedOrigin);
            raceGuard.SetBoundPrimaryTarget("primary-r7");
            AuthorizedDocumentContext ctx = await raceGuard.EnsureAuthorizedDocumentAsync(client, ct: cts.Token);
            await serverTask;
            Assert.True(ctx.Decision.IsAuthorized);
            Assert.Equal("https://app.example", raceGuard.InitialAuthorizedOrigin);
        }

        // 4. Round-8 (Claude N-3): 并发首次主帧导航锁定 Origin 时单锁原子裁决，不可放行跨 Origin 抢占
        {
            var concurrentGuard = new SiteAllowlistGuard(new SiteAllowlistPolicy
            {
                RequireSameOriginAsInitial = true,
                Rules = [new SiteAllowlistRule { HostPattern = "*.example", AllowedSchemes = ["https"] }]
            });
            Task<SiteAccessDecision> t1 = Task.Run(() => concurrentGuard.RecordNavigation("Page.frameNavigated", "main-1", "https://a.example/one", isPrimaryFrame: true));
            Task<SiteAccessDecision> t2 = Task.Run(() => concurrentGuard.RecordNavigation("Page.frameNavigated", "main-1", "https://b.example/two", isPrimaryFrame: true));
            SiteAccessDecision[] results = await Task.WhenAll(t1, t2);
            Assert.Contains(results, r => !r.IsAuthorized);
            AssertDenied(concurrentGuard.ValidateCurrentTarget());
        }

        // 5. Round-10 (Claude P2-A / Codex P2-5 / P2-4): 确定性构造 Lock1->Lock2 间非空白主帧闭合 AllowAboutBlank 窗口，验证锁内重判必须拒绝 about:blank
        {
            var blankRaceGuard = new SiteAllowlistGuard(new SiteAllowlistPolicy
            {
                AllowAboutBlank = true,
                RequireSameOriginAsInitial = true,
                Rules = [new SiteAllowlistRule { HostPattern = "app.example", AllowedSchemes = ["https"] }]
            });

            // 第一段锁内 AllowAboutBlank=true，触发 BeforeCommitLockForTest 时注入非空白未授权 URL（保持 InitialAuthorizedOrigin 为空，仅翻转 _hasObservedNonBlankPrimaryNavigation），
            // 证明第二段锁内完全依赖 ComputeAllowStartupBlankLocked 重判拒绝 about:blank。
            bool hookInvoked = false;
            blankRaceGuard.BeforeCommitLockForTest = () =>
            {
                blankRaceGuard.BeforeCommitLockForTest = null;
                hookInvoked = true;
                SiteAccessDecision evilDecision = blankRaceGuard.RecordNavigation("Page.frameNavigated", "main-r10", "https://evil.example/blocked", isPrimaryFrame: true);
                AssertDenied(evilDecision);
            };

            SiteAccessDecision blankDecision = blankRaceGuard.RecordNavigation("Page.frameNavigated", "main-r10", "about:blank", isPrimaryFrame: true);
            Assert.True(hookInvoked);
            AssertDenied(blankDecision);
            AssertDenied(blankRaceGuard.ValidateCurrentTarget());
        }

        // 6. Round-11 (Codex P2-3): LaunchedProcessHandle 在确认进程退出失败/超时时必须保持 ExitConfirmed=false，仅确认退出才置 true
        {
            using var s1 = new MemoryStream();
            using var s2 = new MemoryStream();
            await using var dummyPipe = CdpPipeClient.FromPipeStreams(s1, s2);
            await using var unconfirmedHandle = new PhantomWin.Adapters.Chromium.Launch.LaunchedProcessHandle(
                processId: 999999,
                dummyPipe,
                loopbackDebuggerUri: null,
                hasExitedProbe: () => false,
                confirmForceTerminate: () => false);
            await unconfirmedHandle.DisposeAsync();
            Assert.False(unconfirmedHandle.ExitConfirmed);

            using var s3 = new MemoryStream();
            using var s4 = new MemoryStream();
            await using var dummyPipe2 = CdpPipeClient.FromPipeStreams(s3, s4);
            await using var confirmedHandle = new PhantomWin.Adapters.Chromium.Launch.LaunchedProcessHandle(
                processId: 999998,
                dummyPipe2,
                loopbackDebuggerUri: null,
                hasExitedProbe: () => false,
                confirmForceTerminate: () => true);
            await confirmedHandle.DisposeAsync();
            Assert.True(confirmedHandle.ExitConfirmed);
        }
    }

    private static void AssertDenied(SiteAccessDecision decision)
    {
        Assert.False(decision.IsAuthorized);
        Assert.Equal(ErrorCode.ERR_NOT_AUTHORIZED, decision.ErrorCode);
    }

    private static async Task SendNullFrameAsync(Stream stream, string json)
    {
        byte[] payload = Utf8NoBom.GetBytes(json);
        byte[] frame = new byte[payload.Length + 1];
        payload.CopyTo(frame, 0);
        frame[^1] = 0;
        await stream.WriteAsync(frame);
        await stream.FlushAsync();
    }

    private static async Task<string> ReadNextNullFrameAsync(Stream stream, CancellationToken ct)
    {
        var ms = new MemoryStream();
        byte[] one = new byte[1];
        while (true)
        {
            int n = await stream.ReadAsync(one, ct);
            if (n == 0)
            {
                throw new EndOfStreamException();
            }

            if (one[0] == 0)
            {
                return Utf8NoBom.GetString(ms.ToArray());
            }

            ms.WriteByte(one[0]);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(3);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.True(condition(), "等待异步事件条件达成超时。");
    }
}
