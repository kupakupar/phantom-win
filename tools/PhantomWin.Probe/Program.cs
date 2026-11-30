using PhantomWin.Probe.Matrix;
using PhantomWin.Probe.Witness;

namespace PhantomWin.Probe;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.WriteLine("PhantomWin.Probe ready");
            return 0;
        }

        string command = args[0];
        switch (command)
        {
            case "--help":
            case "-h":
            case "help":
                PrintUsage(Console.Out);
                return 0;

            case "witness":
                return RunWitness(args[1..]);

            case "matrix":
                return ProbeMatrixRunner.RunMatrix(args[1..]);

            case "ocr-check":
                return WgcAndOcrProbe.RunOcrCheck(args[1..]);

            case "uia-hang-worker":
                return UiaProbeClient.RunHangWorker(args[1..]);

            case "verify-gate":
                return ProbeMatrixRunner.VerifyGate(args[1..]);

            default:
                Console.Error.WriteLine($"Unknown subcommand: '{command}'.");
                PrintUsage(Console.Error);
                return 2;
        }
    }

    private static int RunWitness(string[] witnessArgs)
    {
        if (witnessArgs.Length == 1 && (witnessArgs[0] is "--help" or "-h"))
        {
            PrintUsage(Console.Out);
            return 0;
        }

        if (!WitnessOptions.TryParse(witnessArgs, out WitnessOptions? options, out string? error) || options is null)
        {
            Console.Error.WriteLine($"Argument error: {error}");
            PrintUsage(Console.Error);
            return 2;
        }

        if (options.HeartbeatMs >= 50)
        {
            Console.Error.WriteLine($"Warning: --heartbeat-ms={options.HeartbeatMs} is >= 50ms (zero-intrusion gate requires < 50ms).");
        }

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        Console.CancelKeyPress += cancelHandler;
        try
        {
            WitnessRunner.Run(options, cts.Token);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Witness failed: {ex.Message}");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static void PrintUsage(TextWriter output)
    {
        output.WriteLine("Usage:");
        output.WriteLine("  PhantomWin.Probe witness --out <jsonl_path> [--stop-file <path>] [--duration-ms <ms>] [--heartbeat-ms 25] [--tail-ms 2000]");
        output.WriteLine("  PhantomWin.Probe matrix --out <dir> [--self-contained-exe <path>] [--skip-self-contained-publish]");
        output.WriteLine("  PhantomWin.Probe ocr-check --out <json_path> [--bgra-bin <path> --width <w> --height <h>]");
        output.WriteLine("  PhantomWin.Probe uia-hang-worker --hwnd <hwnd>");
        output.WriteLine("  PhantomWin.Probe verify-gate --milestone M0");
    }
}
