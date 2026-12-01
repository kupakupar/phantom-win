using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Guard;
using PhantomWin.Host.Audit;
using PhantomWin.Host.Ledger;
using PhantomWin.Host.Registry;
using PhantomWin.Host.Supervision;
using PhantomWin.Host.Tools;
using PhantomWin.Policy;

namespace PhantomWin.Host;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Any(a => string.Equals(a, "--probe-worker", StringComparison.OrdinalIgnoreCase)))
        {
            return await RunWorkerProbeAsync().ConfigureAwait(false);
        }

        HostApplicationBuilder builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(args);

        // Stdio MCP 协议独占 stdout，所有日志必须强制重定向到 stderr。
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options =>
        {
            options.LogToStandardErrorThreshold = LogLevel.Trace;
        });

        builder.Services.AddSingleton<PolicyEngine>(_ => new PolicyEngine());
        builder.Services.AddSingleton<ConfirmTokenStore>(_ => new ConfirmTokenStore());
        builder.Services.AddSingleton<LearnedStore>(_ => new LearnedStore());
        builder.Services.AddSingleton<AdmissionTable>(sp => new AdmissionTable(sp.GetRequiredService<LearnedStore>()));
        builder.Services.AddSingleton<CircuitBreaker>(sp => new CircuitBreaker(sp.GetRequiredService<AdmissionTable>()));
        builder.Services.AddSingleton<GuardMonitor>(sp =>
        {
            var monitor = new GuardMonitor(sp.GetRequiredService<CircuitBreaker>());
            monitor.Start();
            return monitor;
        });
        builder.Services.AddSingleton<ManagedBrowserRegistry>();
        builder.Services.AddSingleton<ManagedBrowserSupervisor>();
        builder.Services.AddSingleton<WindowRegistry>(sp =>
        {
            var managedRegistry = sp.GetRequiredService<ManagedBrowserRegistry>();
            return new WindowRegistry(hostEpoch: 1, isManagedBrowserPredicate: managedRegistry.IsManagedBrowserProcess);
        });
        builder.Services.AddSingleton<ObservedSnapshotCache>();
        builder.Services.AddSingleton<ObservedFrameCache>();
        builder.Services.AddSingleton<OperationLedger>(_ => new OperationLedger());
        builder.Services.AddSingleton<AuditLogger>(_ => new AuditLogger());
        builder.Services.AddSingleton<WorkerSupervisor>(_ => new WorkerSupervisor());
        builder.Services.AddSingleton<PhantomWinMcpTools>();
        builder.Services.AddHostedService<SupervisorsShutdownHostedService>();

        builder.Services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation
                {
                    Name = "phantom-win",
                    Version = PhantomWinBuildInfo.CurrentVersion
                };
            })
            .WithStdioServerTransport()
            .WithTools<PhantomWinMcpTools>(CompactFormatter.JsonOptions);

        using IHost host = builder.Build();

        // 预热启动 GuardMonitor，确保在首次 act 之前钩子消息循环已就绪。
        _ = host.Services.GetRequiredService<GuardMonitor>();

        await host.RunAsync().ConfigureAwait(false);
        return 0;
    }

    /// <summary>
    /// 离线激活门禁自检入口：严格绑定同目录 Worker，实发 Ping 校验双方构建标识与 IPC 协议一致后退出。
    /// </summary>
    private static async Task<int> RunWorkerProbeAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var supervisor = new WorkerSupervisor(strictSiblingOnly: true);
        try
        {
            PhantomWin.Contracts.Ipc.PingResult ping = await supervisor.PingAndVerifyIdentityAsync(timeoutMs: 5000, cts.Token).ConfigureAwait(false);
            await supervisor.ShutdownAsync(cts.Token).ConfigureAwait(false);
            string json = JsonSerializer.Serialize(new
            {
                ok = true,
                hostVersion = PhantomWinBuildInfo.CurrentVersion,
                workerVersion = ping.BuildVersion,
                ipcProtocolVersion = ping.IpcProtocolVersion,
                workerPid = ping.WorkerPid,
                workerPath = supervisor.WorkerExecutablePath
            });
            Console.WriteLine(json);
            return 0;
        }
        catch (Exception ex)
        {
            string err = JsonSerializer.Serialize(new
            {
                ok = false,
                hostVersion = PhantomWinBuildInfo.CurrentVersion,
                workerPath = supervisor.WorkerExecutablePath,
                error = ex.Message
            });
            Console.Error.WriteLine(err);
            return 2;
        }
    }

    private sealed class SupervisorsShutdownHostedService(
        WorkerSupervisor workerSupervisor,
        ManagedBrowserSupervisor browserSupervisor) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            try
            {
                await browserSupervisor.ShutdownAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
            }

            try
            {
                await workerSupervisor.ShutdownAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }
}
