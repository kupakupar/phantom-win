using System.Globalization;

namespace PhantomWin.Probe.Witness;

public sealed record WitnessOptions(
    string OutputPath,
    string? StopFilePath,
    int? DurationMs,
    int HeartbeatMs,
    int TailMs)
{
    public const int DefaultHeartbeatMs = 25;
    public const int DefaultTailMs = 2000;

    public static bool TryParse(string[] args, out WitnessOptions? options, out string? error)
    {
        options = null;
        error = null;

        string? outputPath = null;
        string? stopFilePath = null;
        int? durationMs = null;
        int heartbeatMs = DefaultHeartbeatMs;
        int tailMs = DefaultTailMs;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string key;
            string? inlineValue = null;

            int eqIndex = arg.IndexOf('=');
            if (eqIndex > 0 && arg.StartsWith("--", StringComparison.Ordinal))
            {
                key = arg[..eqIndex];
                inlineValue = arg[(eqIndex + 1)..];
            }
            else
            {
                key = arg;
            }

            string? ReadValue()
            {
                if (inlineValue is not null)
                {
                    return inlineValue;
                }

                if (i + 1 >= args.Length)
                {
                    return null;
                }

                return args[++i];
            }

            switch (key)
            {
                case "--out":
                    outputPath = ReadValue();
                    if (string.IsNullOrWhiteSpace(outputPath))
                    {
                        error = "Missing value for --out.";
                        return false;
                    }
                    break;

                case "--stop-file":
                    stopFilePath = ReadValue();
                    if (string.IsNullOrWhiteSpace(stopFilePath))
                    {
                        error = "Missing value for --stop-file.";
                        return false;
                    }
                    break;

                case "--duration-ms":
                {
                    string? raw = ReadValue();
                    if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed < 0)
                    {
                        error = $"Invalid --duration-ms value: '{raw ?? "<missing>"}'. Expected non-negative integer.";
                        return false;
                    }
                    durationMs = parsed;
                    break;
                }

                case "--heartbeat-ms":
                {
                    string? raw = ReadValue();
                    if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed <= 0)
                    {
                        error = $"Invalid --heartbeat-ms value: '{raw ?? "<missing>"}'. Expected positive integer.";
                        return false;
                    }
                    heartbeatMs = parsed;
                    break;
                }

                case "--tail-ms":
                {
                    string? raw = ReadValue();
                    if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed < 0)
                    {
                        error = $"Invalid --tail-ms value: '{raw ?? "<missing>"}'. Expected non-negative integer.";
                        return false;
                    }
                    tailMs = parsed;
                    break;
                }

                default:
                    error = $"Unknown option for witness: '{arg}'.";
                    return false;
            }
        }

        if (string.IsNullOrWhiteSpace(outputPath))
        {
            error = "Missing required --out <jsonl_path> argument.";
            return false;
        }

        options = new WitnessOptions(
            Path.GetFullPath(outputPath),
            string.IsNullOrWhiteSpace(stopFilePath) ? null : Path.GetFullPath(stopFilePath),
            durationMs,
            heartbeatMs,
            tailMs);

        return true;
    }
}
