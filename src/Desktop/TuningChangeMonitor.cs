namespace SuperDecoder;

internal sealed record TuningChangeNotice(
    Snapshot Previous,
    long OldFrequency,
    string OldDetector,
    long NewFrequency,
    string NewDetector,
    Mode PreviousMode,
    bool FrequencyChanged,
    bool DetectorChanged);

/// <summary>
/// Watches the live SDR# snapshot stream and emits one notice when the host tuning
/// frequency or detector changes while a saveable reception result is still held.
/// Pure logic so the prompt flow is unit-testable without showing a dialog.
/// </summary>
internal sealed class TuningChangeMonitor
{
    private Snapshot? _lastSnapshot;
    private Snapshot? _lastSaveable;

    public int PendingCount => _lastSaveable is null ? 0 : 1;

    public void Reset()
    {
        _lastSnapshot = null;
        _lastSaveable = null;
    }

    public TuningChangeNotice? Observe(Snapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        TuningChangeNotice? notice = null;
        if (_lastSnapshot is { } previousSnapshot &&
            _lastSaveable is { } previousSaveable &&
            IsLive(previousSnapshot) &&
            IsLive(snapshot))
        {
            bool frequencyChanged = snapshot.Frequency > 0 &&
                previousSnapshot.Frequency > 0 &&
                snapshot.Frequency != previousSnapshot.Frequency;
            bool detectorChanged = !string.IsNullOrEmpty(snapshot.Detector) &&
                !string.IsNullOrEmpty(previousSnapshot.Detector) &&
                !string.Equals(snapshot.Detector, previousSnapshot.Detector, StringComparison.OrdinalIgnoreCase);

            if (frequencyChanged || detectorChanged)
            {
                notice = new TuningChangeNotice(
                    previousSaveable,
                    previousSaveable.Frequency,
                    previousSaveable.Detector ?? string.Empty,
                    snapshot.Frequency,
                    snapshot.Detector ?? string.Empty,
                    previousSaveable.Mode,
                    frequencyChanged,
                    detectorChanged);
                _lastSaveable = null;
            }
        }

        _lastSnapshot = snapshot;
        _lastSaveable = snapshot.CanSave && snapshot.Frequency > 0 && IsLive(snapshot)
            ? snapshot
            : null;

        return notice;
    }

    private static bool IsLive(Snapshot snapshot) =>
        string.Equals(snapshot.Source, "SDR#", StringComparison.Ordinal);
}
