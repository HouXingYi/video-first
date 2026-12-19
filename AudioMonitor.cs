using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace VideoFirst;

internal readonly record struct AudioSnapshot(
    bool OtherAppAudible,
    bool NetEaseAudible,
    bool NetEaseRunning,
    long NetEaseInstance = 0,
    IReadOnlySet<string>? OtherAppProcessNames = null);

// Create, read and dispose this monitor on the same background MTA thread.
internal sealed class AudioMonitor : IDisposable
{
    private const float AudiblePeak = 0.001f;
    private const int RefreshIntervalMs = 750;
    private static readonly int WindowsSessionId = GetWindowsSessionId();

    private readonly Dictionary<string, Endpoint> endpoints = new(StringComparer.Ordinal);
    private MMDeviceEnumerator? enumerator;
    private long nextRefresh;
    private bool netEaseRunning;
    private long netEaseInstance;

    internal AudioSnapshot Read()
    {
        long now = Environment.TickCount64;
        if (now >= nextRefresh)
        {
            nextRefresh = now + RefreshIntervalMs;
            Refresh();
        }

        bool otherAppAudible = false;
        bool netEaseAudible = false;
        HashSet<string>? otherAppProcessNames = null;
        foreach (Endpoint endpoint in endpoints.Values)
        {
            endpoint.Read(ref otherAppAudible, ref netEaseAudible, ref otherAppProcessNames);
        }

        return new AudioSnapshot(
            otherAppAudible, netEaseAudible, netEaseRunning || netEaseAudible, netEaseInstance, otherAppProcessNames);
    }

    private void Refresh()
    {
        var processSources = new Dictionary<uint, Source>();
        Process[] netEaseProcesses = Process.GetProcessesByName("cloudmusic");
        netEaseRunning = netEaseProcesses.Length > 0;
        netEaseInstance = 0;
        foreach (Process process in netEaseProcesses)
        {
            using (process)
            {
                uint processId = (uint)process.Id;
                try
                {
                    if (process.SessionId != WindowsSessionId)
                    {
                        processSources[processId] = Source.Ignored;
                        continue;
                    }

                    processSources[processId] = Source.NetEase;
                    if (process.HasExited)
                    {
                        continue;
                    }

                    // The oldest same-session process stays stable when the player's audio helpers change.
                    long startedAt = process.StartTime.ToUniversalTime().Ticks;
                    if (netEaseInstance == 0 || startedAt < netEaseInstance)
                    {
                        netEaseInstance = startedAt;
                    }
                }
                catch (Exception error) when (error is Win32Exception or InvalidOperationException)
                {
                    // The name lookup still identifies this PID as NetEase when other details are unavailable.
                    processSources.TryAdd(processId, Source.NetEase);
                }
            }
        }

        var present = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            enumerator ??= new MMDeviceEnumerator();
            using MMDeviceCollection devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            int count = devices.Count;
            for (int index = 0; index < count; index++)
            {
                MMDevice? candidate = null;
                try
                {
                    candidate = devices[index];
                    string id = candidate.ID;
                    present.Add(id);
                    if (!endpoints.TryGetValue(id, out Endpoint? endpoint))
                    {
                        endpoint = new Endpoint(candidate);
                        endpoints.Add(id, endpoint);
                        candidate = null;
                    }

                    endpoint.RefreshSessions(processSources);
                }
                catch (Exception error) when (IsUnavailable(error))
                {
                    // An endpoint can disconnect while its ID or sessions are being read.
                }
                finally
                {
                    candidate?.Dispose();
                }
            }
        }
        catch (Exception error) when (IsUnavailable(error))
        {
            // Retry enumeration on the next refresh when the audio service is temporarily unavailable.
        }

        foreach (string id in endpoints.Keys.Where(id => !present.Contains(id)).ToArray())
        {
            endpoints[id].Dispose();
            endpoints.Remove(id);
        }
    }

    private static int GetWindowsSessionId()
    {
        using Process current = Process.GetCurrentProcess();
        return current.SessionId;
    }

    private static Source Classify(uint processId)
    {
        try
        {
            using Process process = Process.GetProcessById((int)processId);
            if (process.SessionId != WindowsSessionId)
            {
                return Source.Ignored;
            }

            string name = process.ProcessName;
            return name.Equals("cloudmusic", StringComparison.OrdinalIgnoreCase)
                ? Source.NetEase
                : new Source(name);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // An observable audio session can still compete when its process metadata is unavailable.
            return default;
        }
    }

    private static bool IsUnavailable(Exception error) =>
        error is COMException or InvalidOperationException or NotSupportedException;

    public void Dispose()
    {
        foreach (Endpoint endpoint in endpoints.Values)
        {
            endpoint.Dispose();
        }

        endpoints.Clear();
        enumerator?.Dispose();
        enumerator = null;
    }

    private sealed class Endpoint(MMDevice device) : IDisposable
    {
        private readonly List<(AudioSessionControl Session, Source Source)> sessions = [];
        private AudioSessionManager? manager;

        internal void RefreshSessions(Dictionary<uint, Source> processSources)
        {
            ClearSessions();
            if (manager is null)
            {
                manager = device.AudioSessionManager;
            }
            else
            {
                manager.RefreshSessions();
            }

            SessionCollection available = manager.Sessions;
            int count = available.Count;
            for (int index = 0; index < count; index++)
            {
                AudioSessionControl? session = null;
                try
                {
                    session = available[index];
                    uint processId = session.GetProcessID;
                    if (processId == 0 || session.IsSystemSoundsSession)
                    {
                        continue;
                    }

                    if (!processSources.TryGetValue(processId, out Source source))
                    {
                        source = Classify(processId);
                        processSources.Add(processId, source);
                    }

                    if (!source.IsIgnored)
                    {
                        sessions.Add((session, source));
                        session = null;
                    }
                }
                catch (Exception error) when (IsUnavailable(error))
                {
                    // The session may have ended after enumeration.
                }
                finally
                {
                    session?.Dispose();
                }
            }
        }

        internal void Read(
            ref bool otherAppAudible, ref bool netEaseAudible, ref HashSet<string>? otherAppProcessNames)
        {
            if (sessions.Count == 0)
            {
                return;
            }

            try
            {
                AudioEndpointVolume volume = device.AudioEndpointVolume;
                if (volume.Mute || volume.MasterVolumeLevelScalar <= 0)
                {
                    return;
                }
            }
            catch (Exception error) when (IsUnavailable(error))
            {
                return;
            }

            foreach ((AudioSessionControl session, Source source) in sessions)
            {
                try
                {
                    if (session.State != AudioSessionState.AudioSessionStateActive)
                    {
                        continue;
                    }

                    SimpleAudioVolume volume = session.SimpleAudioVolume;
                    if (volume.Mute || volume.Volume <= 0 ||
                        !(session.AudioMeterInformation.MasterPeakValue >= AudiblePeak))
                    {
                        continue;
                    }

                    if (source.IsNetEase)
                    {
                        netEaseAudible = true;
                    }
                    else
                    {
                        otherAppAudible = true;
                        if (source.ProcessName is { Length: > 0 } processName)
                        {
                            (otherAppProcessNames ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(processName);
                        }
                    }
                }
                catch (Exception error) when (IsUnavailable(error))
                {
                    // A stale or unmeterable session must not trigger a pause.
                }
            }
        }

        private void ClearSessions()
        {
            foreach (var entry in sessions)
            {
                entry.Session.Dispose();
            }

            sessions.Clear();
        }

        public void Dispose()
        {
            ClearSessions();
            device.Dispose();
        }
    }

    private readonly record struct Source(string? ProcessName, bool IsNetEase = false, bool IsIgnored = false)
    {
        internal static Source NetEase { get; } = new(null, IsNetEase: true);
        internal static Source Ignored { get; } = new(null, IsIgnored: true);
    }
}
