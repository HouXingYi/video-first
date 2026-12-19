using System;

namespace VideoFirst;

internal sealed class PlaybackRule
{
    private static readonly TimeSpan OtherAppSoundNeeded = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan OtherAppSoundGap = TimeSpan.FromMilliseconds(450);
    private static readonly TimeSpan OtherAppsQuietToRearm = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan NetEaseQuietToRearm = TimeSpan.FromMilliseconds(1600);
    private static readonly TimeSpan MaximumSampleGap = TimeSpan.FromMilliseconds(450);

    private TimeSpan? lastSampleAt;
    private TimeSpan? otherAppsQuietSince;
    private TimeSpan? netEaseQuietSince;
    private TimeSpan otherAppsAudibleTime;
    private bool lastSampleHadOtherAppSound;
    private bool otherAppSoundQualified;
    private bool pauseRequested;
    private bool pauseFailed;

    internal bool Update(AudioSnapshot snapshot, TimeSpan now)
    {
        var sampleGap = now - (lastSampleAt ?? now);
        if (sampleGap < TimeSpan.Zero || sampleGap > MaximumSampleGap)
        {
            // A monitoring gap is neither audible time nor evidence of silence.
            otherAppsQuietSince = null;
            netEaseQuietSince = null;
            otherAppsAudibleTime = TimeSpan.Zero;
            lastSampleHadOtherAppSound = false;
            otherAppSoundQualified = false;
        }

        lastSampleAt = now;

        if (!snapshot.OtherAppAudible)
            otherAppsQuietSince ??= now;

        if (otherAppsQuietSince is { } otherAppsQuietStart)
        {
            var quietFor = now - otherAppsQuietStart;
            if (quietFor >= OtherAppSoundGap)
                otherAppsAudibleTime = TimeSpan.Zero;

            if (quietFor >= OtherAppsQuietToRearm)
            {
                otherAppSoundQualified = false;
                ClearPauseRequest();
            }
        }

        if (snapshot.OtherAppAudible)
        {
            otherAppsQuietSince = null;
            // Count only intervals bracketed by two audible samples. Short speech
            // gaps preserve accumulated sound without counting as sound themselves.
            if (lastSampleHadOtherAppSound)
                otherAppsAudibleTime += sampleGap;

            otherAppSoundQualified |= otherAppsAudibleTime >= OtherAppSoundNeeded;
        }

        lastSampleHadOtherAppSound = snapshot.OtherAppAudible;

        if (!snapshot.NetEaseRunning)
        {
            netEaseQuietSince = null;
            ClearPauseRequest();
            return false;
        }

        if (!snapshot.NetEaseAudible)
            netEaseQuietSince ??= now;

        // A confirmed pause can be followed by a manual restart during competing playback.
        // After a failed command, require a new competing playback episode or a
        // NetEase restart so an ineffective toggle is not repeatedly sent.
        if (!pauseFailed && netEaseQuietSince is { } netEaseQuietStart &&
            now - netEaseQuietStart >= NetEaseQuietToRearm)
        {
            ClearPauseRequest();
        }

        if (snapshot.NetEaseAudible)
            netEaseQuietSince = null;

        if (pauseRequested || !otherAppSoundQualified ||
            !snapshot.OtherAppAudible || !snapshot.NetEaseAudible)
        {
            return false;
        }

        pauseRequested = true;
        return true;
    }

    internal void MarkPauseFailed()
    {
        pauseFailed = pauseRequested;
    }

    internal void Reset()
    {
        lastSampleAt = null;
        otherAppsQuietSince = null;
        netEaseQuietSince = null;
        otherAppsAudibleTime = TimeSpan.Zero;
        lastSampleHadOtherAppSound = false;
        otherAppSoundQualified = false;
        ClearPauseRequest();
    }

    private void ClearPauseRequest()
    {
        pauseRequested = false;
        pauseFailed = false;
    }
}
