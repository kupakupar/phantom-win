using System.Globalization;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;

namespace PhantomWin.Contracts.Elements;

public readonly record struct ElementRef(int SnapshotSeq, int Index)
{
    public string SnapshotId => $"s{SnapshotSeq}";

    public override string ToString() => $"s{SnapshotSeq}:e{Index}";

    public static bool TryParse(string? raw, out ElementRef result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        int colon = raw.IndexOf(':');
        if (colon <= 1 || colon >= raw.Length - 2)
        {
            return false;
        }

        if (raw[0] != 's' || raw[colon + 1] != 'e')
        {
            return false;
        }

        if (!int.TryParse(raw.AsSpan(1, colon - 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int seq) || seq <= 0)
        {
            return false;
        }

        if (!int.TryParse(raw.AsSpan(colon + 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) || idx <= 0)
        {
            return false;
        }

        result = new ElementRef(seq, idx);
        return true;
    }
}

public sealed record ElementFingerprint(
    int[] RuntimeId,
    string ControlType,
    string AutomationId,
    string Name,
    string AncestorPathHash,
    long WindowGeneration,
    ScreenRect Bounds);

public sealed record ObservedElement(
    ElementRef Ref,
    ElementFingerprint Fingerprint,
    bool IsEnabled,
    bool IsOffscreen,
    bool IsPassword,
    IReadOnlyList<ActionKind> SupportedActions,
    string? SafeValuePreview = null);

public sealed record ElementSnapshotSummary(
    string SnapshotId,
    int SnapshotSeq,
    WindowRef WindowRef,
    long WindowGeneration,
    int WorkerEpoch,
    DateTimeOffset CapturedAtUtc,
    IReadOnlyList<ObservedElement> Elements,
    bool Truncated,
    int TotalVisited);
