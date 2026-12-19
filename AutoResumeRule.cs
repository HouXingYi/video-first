namespace VideoFirst;

internal sealed class AutoResumeRule
{
    private static readonly TimeSpan OtherAppsQuietNeeded = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaximumObservationGap = TimeSpan.FromMilliseconds(600);

    private readonly HashSet<string> observedAppNames = new(StringComparer.OrdinalIgnoreCase);
    private ResumeTarget? target;
    private long netEaseInstance;
    private TimeSpan? lastObservation;
    private TimeSpan? otherAppsQuietSince;

    internal bool HasPendingPause => target is not null;
    internal IReadOnlySet<string> ObservedAppNames => observedAppNames;

    internal void RecordPause(ResumeTarget pausedTarget, AudioSnapshot duringPause)
    {
        Clear();
        if (duringPause.NetEaseInstance != 0)
        {
            target = pausedTarget;
            netEaseInstance = duringPause.NetEaseInstance;
            ObserveOtherApps(duringPause);
        }
    }

    internal bool OwnsPausedPlayback(AudioSnapshot audio) =>
        target is not null && audio.NetEaseRunning && !audio.NetEaseAudible &&
        audio.NetEaseInstance == netEaseInstance;

    internal ResumeTarget? Update(AudioSnapshot audio, TimeSpan now)
    {
        if (!OwnsPausedPlayback(audio))
        {
            Clear();
            return null;
        }

        var sampleGap = now - (lastObservation ?? now);
        lastObservation = now;
        if (audio.OtherAppAudible || sampleGap < TimeSpan.Zero || sampleGap > MaximumObservationGap)
        {
            otherAppsQuietSince = null;
        }

        if (audio.OtherAppAudible)
        {
            ObserveOtherApps(audio);
            return null;
        }

        otherAppsQuietSince ??= now;
        return now - otherAppsQuietSince.Value >= OtherAppsQuietNeeded ? target : null;
    }

    private void ObserveOtherApps(AudioSnapshot audio)
    {
        if (audio.OtherAppProcessNames is { } names)
        {
            observedAppNames.UnionWith(names);
        }
    }

    internal void Clear()
    {
        target = null;
        netEaseInstance = 0;
        lastObservation = null;
        otherAppsQuietSince = null;
        observedAppNames.Clear();
    }
}
