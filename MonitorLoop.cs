using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VideoFirst;

internal sealed record MonitorStatus(string Listening, string LastAction, bool Testing);

internal sealed class MonitorLoop : IDisposable
{
    private static readonly TimeSpan SamplePeriod = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan OtherMediaCheckPeriod = TimeSpan.FromMilliseconds(750);
    private readonly Func<VideoFirstSettings> readSettings;
    private readonly CancellationTokenSource shutdown = new();
    private readonly Thread worker;
    private volatile MonitorStatus status = new("正在启动监测…", "等待首次暂停。", false);
    private int manualTest;
    private bool started;

    internal MonitorLoop(Func<VideoFirstSettings> readSettings)
    {
        this.readSettings = readSettings;
        worker = new Thread(Run) { IsBackground = true, Name = "VideoFirst audio monitor" };
        worker.SetApartmentState(ApartmentState.MTA);
    }

    internal MonitorStatus Status => status;

    internal void Start()
    {
        if (started)
        {
            return;
        }

        started = true;
        worker.Start();
    }

    internal void TestPause()
    {
        Interlocked.Exchange(ref manualTest, 1);
    }

    private void Run()
    {
        var token = shutdown.Token;
        var clock = Stopwatch.StartNew();
        var pauseRule = new PlaybackRule();
        var resumeRule = new AutoResumeRule();
        var controller = new NetEasePauseController();
        var nextOtherMediaCheck = TimeSpan.Zero;
        VideoFirstSettings? previousSettings = null;
        AudioMonitor? audio = null;
        var lastAction = status.LastAction;

        try
        {
            while (!token.IsCancellationRequested)
            {
                var options = readSettings();
                if (options != previousSettings)
                {
                    pauseRule.Reset();
                    resumeRule.Clear();
                    if (previousSettings is not null)
                    {
                        lastAction = "等待下一次自动暂停。";
                    }
                    previousSettings = options;
                }

                var test = Interlocked.Exchange(ref manualTest, 0) != 0;
                if (!options.Enabled && !test)
                {
                    status = new("自动暂停已停用。", lastAction, false);
                    token.WaitHandle.WaitOne(SamplePeriod);
                    continue;
                }

                var automaticPause = false;
                try
                {
                    audio ??= new AudioMonitor();
                    var snapshot = audio.Read();
                    var listening = Describe(snapshot, options.Enabled);
                    var hadPendingPause = resumeRule.HasPendingPause;
                    var resumeTarget = options.Enabled && options.AutoResume
                        ? resumeRule.Update(snapshot, clock.Elapsed)
                        : null;
                    if (hadPendingPause && !resumeRule.HasPendingPause)
                    {
                        lastAction = "网易云播放状态已变化，本轮自动恢复已取消。";
                    }

                    automaticPause = options.Enabled && pauseRule.Update(snapshot, clock.Elapsed);

                    if (test || automaticPause)
                    {
                        resumeRule.Clear();
                        status = new(listening, test ? "正在测试暂停网易云…" : "正在暂停网易云…", true);
                        var requestedAt = clock.Elapsed;
                        AudioSnapshot ReadPauseAudio()
                        {
                            var latest = ReadFreshAudio(options, token);
                            return !test && clock.Elapsed - requestedAt >= TimeSpan.FromMilliseconds(500) &&
                                !latest.OtherAppAudible ? default : latest;
                        }

                        var result = controller.TryPauseAsync(options.Shortcut, ReadPauseAudio, token)
                            .GetAwaiter().GetResult();

                        if (result.Sent && WaitForNetEaseSilence(audio, token))
                        {
                            var afterPause = audio.Read();
                            lastAction = "已发送暂停，检测到网易云停止出声。";
                            if (!test && automaticPause && options.AutoResume && readSettings() == options &&
                                result.Target is { } pausedTarget && snapshot.NetEaseInstance != 0 &&
                                afterPause.NetEaseInstance == snapshot.NetEaseInstance &&
                                afterPause.NetEaseRunning && !afterPause.NetEaseAudible)
                            {
                                resumeRule.RecordPause(pausedTarget, snapshot);
                                resumeRule.Update(afterPause, clock.Elapsed);
                                nextOtherMediaCheck = TimeSpan.Zero;
                                lastAction = "已暂停网易云，等待其他应用全部停止出声后恢复。";
                            }
                        }
                        else
                        {
                            lastAction = result.Sent
                                ? "已发送暂停，但网易云仍在出声。请检查播放/暂停快捷键。"
                                : result.Message;
                            if (automaticPause)
                            {
                                pauseRule.MarkPauseFailed();
                            }
                        }

                        listening = Describe(audio.Read(), options.Enabled);
                    }
                    else if (resumeTarget is not null && clock.Elapsed >= nextOtherMediaCheck)
                    {
                        var playing = controller.IsOtherMediaPlayingAsync(resumeRule.ObservedAppNames, token).GetAwaiter().GetResult();
                        nextOtherMediaCheck = clock.Elapsed + OtherMediaCheckPeriod;
                        if (!playing)
                        {
                            AudioSnapshot? renewedOtherAppAudio = null;
                            AudioSnapshot ReadResumeAudio()
                            {
                                var latest = ReadFreshAudio(options, token);
                                if (!resumeRule.OwnsPausedPlayback(latest))
                                {
                                    return default;
                                }

                                if (latest.OtherAppAudible)
                                {
                                    renewedOtherAppAudio = latest;
                                    return default;
                                }

                                return latest;
                            }

                            status = new(listening, "正在恢复网易云播放…", true);
                            try
                            {
                                var result = controller.TryResumeAsync(resumeTarget, ReadResumeAudio, token)
                                    .GetAwaiter().GetResult();
                                if (!result.Sent && renewedOtherAppAudio is { } renewed)
                                {
                                    resumeRule.Update(renewed, clock.Elapsed);
                                }
                                else
                                {
                                    lastAction = result.Message;
                                    resumeRule.Clear();
                                }
                            }
                            catch
                            {
                                resumeRule.Clear();
                                throw;
                            }

                            listening = Describe(audio.Read(), options.Enabled);
                        }
                    }

                    status = new(listening, lastAction, false);
                }
                catch (Exception error) when (error is COMException or InvalidOperationException or
                                                     NotSupportedException or UnauthorizedAccessException)
                {
                    audio?.Dispose();
                    audio = null;
                    if (automaticPause)
                    {
                        pauseRule.MarkPauseFailed();
                    }
                    status = new("正在重新连接 Windows 音频设备…", lastAction, false);
                    token.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(750));
                }

                token.WaitHandle.WaitOne(SamplePeriod);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            audio?.Dispose();
        }
    }

    private AudioSnapshot ReadFreshAudio(VideoFirstSettings expected, CancellationToken token)
    {
        if (token.IsCancellationRequested || readSettings() != expected)
        {
            return default;
        }

        using var audio = new AudioMonitor();
        var snapshot = audio.Read();
        return token.IsCancellationRequested || readSettings() != expected ? default : snapshot;
    }

    private static bool WaitForNetEaseSilence(AudioMonitor audio, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        TimeSpan? silentSince = null;
        while (clock.Elapsed < TimeSpan.FromSeconds(1.8))
        {
            token.ThrowIfCancellationRequested();
            if (audio.Read().NetEaseAudible)
            {
                silentSince = null;
            }
            else
            {
                silentSince ??= clock.Elapsed;
                if (clock.Elapsed - silentSince.Value >= TimeSpan.FromMilliseconds(450))
                {
                    return true;
                }
            }

            token.WaitHandle.WaitOne(SamplePeriod);
        }

        return false;
    }

    private static string Describe(AudioSnapshot snapshot, bool enabled)
    {
        if (!enabled)
        {
            return "自动暂停已停用。";
        }

        var otherApps = snapshot.OtherAppAudible ? "其他应用有声" : "等待其他应用出声";
        var music = snapshot.NetEaseAudible ? "网易云有声"
            : snapshot.NetEaseRunning ? "网易云当前无声" : "网易云未运行";
        return $"{otherApps}  ·  {music}";
    }

    public void Dispose()
    {
        shutdown.Cancel();
        if (!started || worker.Join(TimeSpan.FromSeconds(1)))
        {
            shutdown.Dispose();
        }
    }
}
