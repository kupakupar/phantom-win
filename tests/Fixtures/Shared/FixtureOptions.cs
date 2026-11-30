using System;
using System.Globalization;

namespace Fixture.Shared;

internal enum FixtureDpiMode
{
    Unaware = 0,
    System = 1,
    Pmv2 = 2
}

internal enum FixtureWindowState
{
    Normal = 0,
    Minimized = 1,
    Offscreen = 2
}

internal enum FixtureBehaviorKind
{
    None = 0,
    StealFocusOnInvoke = 1,
    FocusBounce = 2,
    DelayedModal = 3,
    HangProvider = 4,
    RecreateWindow = 5,
    ClipboardWrite = 6,
    CaptureProtected = 7
}

internal readonly record struct FixtureBounds(int X, int Y, int Width, int Height);

internal readonly record struct FixtureBehavior(
    FixtureBehaviorKind Kind,
    int ParameterMs,
    string RawValue);

internal sealed class FixtureOptions
{
    public string Title { get; init; } = string.Empty;
    public string? ReadyFile { get; init; }
    public string? StopFile { get; init; }
    public string? EventsFile { get; init; }
    public FixtureDpiMode DpiMode { get; init; } = FixtureDpiMode.Pmv2;
    public FixtureWindowState WindowState { get; init; } = FixtureWindowState.Normal;
    public FixtureBounds Bounds { get; init; } = new(100, 100, 800, 600);
    public FixtureBehavior Behavior { get; init; } = new(FixtureBehaviorKind.None, 0, "none");
    public bool AutoTrigger { get; init; }

    public static FixtureOptions Parse(string[] args, string defaultTitle)
    {
        string title = defaultTitle;
        string? readyFile = null;
        string? stopFile = null;
        string? eventsFile = null;
        FixtureDpiMode dpiMode = FixtureDpiMode.Pmv2;
        FixtureWindowState windowState = FixtureWindowState.Normal;
        FixtureBounds bounds = new(100, 100, 800, 600);
        FixtureBehavior behavior = new(FixtureBehaviorKind.None, 0, "none");
        bool autoTrigger = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.IsNullOrWhiteSpace(arg))
            {
                continue;
            }

            string key;
            string? inlineValue = null;
            int eqIndex = arg.IndexOf('=');
            if (eqIndex > 0)
            {
                key = arg[..eqIndex];
                inlineValue = arg[(eqIndex + 1)..];
            }
            else
            {
                key = arg;
            }

            string ReadValue(string optionName)
            {
                if (inlineValue is not null)
                {
                    return inlineValue;
                }

                if (i + 1 >= args.Length)
                {
                    throw new ArgumentException($"Missing value for option '{optionName}'.");
                }

                return args[++i];
            }

            switch (key.ToLowerInvariant())
            {
                case "--title":
                    title = ReadValue("--title");
                    break;
                case "--ready-file":
                    readyFile = ReadValue("--ready-file");
                    break;
                case "--stop-file":
                    stopFile = ReadValue("--stop-file");
                    break;
                case "--events-file":
                    eventsFile = ReadValue("--events-file");
                    break;
                case "--dpi":
                    dpiMode = ParseDpiMode(ReadValue("--dpi"));
                    break;
                case "--state":
                    windowState = ParseWindowState(ReadValue("--state"));
                    break;
                case "--bounds":
                    bounds = ParseBounds(ReadValue("--bounds"));
                    break;
                case "--behavior":
                    behavior = ParseBehavior(ReadValue("--behavior"));
                    break;
                case "--auto-trigger":
                    autoTrigger = inlineValue is null || bool.Parse(inlineValue);
                    break;
                default:
                    throw new ArgumentException($"Unknown option '{key}'.");
            }
        }

        return new FixtureOptions
        {
            Title = title,
            ReadyFile = readyFile,
            StopFile = stopFile,
            EventsFile = eventsFile,
            DpiMode = dpiMode,
            WindowState = windowState,
            Bounds = bounds,
            Behavior = behavior,
            AutoTrigger = autoTrigger
        };
    }

    private static FixtureDpiMode ParseDpiMode(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "unaware" => FixtureDpiMode.Unaware,
            "system" => FixtureDpiMode.System,
            "pmv2" => FixtureDpiMode.Pmv2,
            _ => throw new ArgumentException($"Invalid --dpi value '{value}'. Expected unaware|system|pmv2.")
        };

    private static FixtureWindowState ParseWindowState(string value) =>
        value.Trim().ToLowerInvariant() switch
        {
            "normal" => FixtureWindowState.Normal,
            "minimized" => FixtureWindowState.Minimized,
            "offscreen" => FixtureWindowState.Offscreen,
            _ => throw new ArgumentException($"Invalid --state value '{value}'. Expected normal|minimized|offscreen.")
        };

    private static FixtureBounds ParseBounds(string value)
    {
        string[] parts = value.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 4 ||
            !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int x) ||
            !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int y) ||
            !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) ||
            !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) ||
            w <= 0 ||
            h <= 0)
        {
            throw new ArgumentException($"Invalid --bounds value '{value}'. Expected x,y,w,h with w>0, h>0.");
        }

        return new FixtureBounds(x, y, w, h);
    }

    private static FixtureBehavior ParseBehavior(string value)
    {
        string raw = value.Trim();
        string lower = raw.ToLowerInvariant();
        if (lower == "none")
        {
            return new FixtureBehavior(FixtureBehaviorKind.None, 0, raw);
        }

        if (lower == "steal-focus-on-invoke")
        {
            return new FixtureBehavior(FixtureBehaviorKind.StealFocusOnInvoke, 0, raw);
        }

        if (lower == "focus-bounce")
        {
            return new FixtureBehavior(FixtureBehaviorKind.FocusBounce, 0, raw);
        }

        if (lower == "recreate-window")
        {
            return new FixtureBehavior(FixtureBehaviorKind.RecreateWindow, 0, raw);
        }

        if (lower == "clipboard-write")
        {
            return new FixtureBehavior(FixtureBehaviorKind.ClipboardWrite, 0, raw);
        }

        if (lower == "capture-protected")
        {
            return new FixtureBehavior(FixtureBehaviorKind.CaptureProtected, 0, raw);
        }

        if (lower == "delayed-modal" || lower.StartsWith("delayed-modal:", StringComparison.Ordinal))
        {
            int ms = ParseDurationSuffix(lower, "delayed-modal", 800);
            return new FixtureBehavior(FixtureBehaviorKind.DelayedModal, ms, raw);
        }

        if (lower == "hang-provider" || lower.StartsWith("hang-provider:", StringComparison.Ordinal))
        {
            int ms = ParseDurationSuffix(lower, "hang-provider", 10000);
            return new FixtureBehavior(FixtureBehaviorKind.HangProvider, ms, raw);
        }

        throw new ArgumentException($"Invalid --behavior value '{value}'.");
    }

    private static int ParseDurationSuffix(string lower, string prefix, int defaultMs)
    {
        if (lower.Length == prefix.Length)
        {
            return defaultMs;
        }

        string suffix = lower[(prefix.Length + 1)..];
        if (!int.TryParse(suffix, NumberStyles.Integer, CultureInfo.InvariantCulture, out int ms) || ms < 0)
        {
            throw new ArgumentException($"Invalid duration in --behavior '{lower}'.");
        }

        return ms;
    }
}
