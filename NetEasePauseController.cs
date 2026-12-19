using System.Runtime.InteropServices;
using Windows.Media.Control;
using PlaybackStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

namespace VideoFirst;

internal readonly record struct Shortcut(Keys Key, bool Control, bool Alt, bool Shift)
{
    internal static Shortcut Default => new(Keys.P, Control: true, Alt: true, Shift: false);

    internal bool IsSupported => Control && (Alt || Shift) && Key != Keys.F12 &&
        (Key is >= Keys.A and <= Keys.Z or >= Keys.D0 and <= Keys.D9 or >= Keys.F1 and <= Keys.F24);

    public override string ToString()
    {
        var keyName = Key is >= Keys.D0 and <= Keys.D9
            ? ((char)(int)Key).ToString()
            : Key.ToString();
        return $"{(Control ? "Ctrl+" : "")}{(Alt ? "Alt+" : "")}{(Shift ? "Shift+" : "")}{keyName}";
    }
}

internal sealed record ResumeTarget(GlobalSystemMediaTransportControlsSession? Session, Shortcut? Shortcut);

internal readonly record struct PauseResult(bool Sent, string Message, ResumeTarget? Target = null);

internal sealed class NetEasePauseController
{
    private static readonly TimeSpan MediaControlTimeout = TimeSpan.FromSeconds(2);
    private static readonly Dictionary<string, string[]> MediaSourceAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = ["GoogleChrome"],
        ["msedge"] = ["MicrosoftEdge", "Microsoft Edge"],
        ["brave"] = ["BraveBrowser"],
        ["opera"] = ["OperaGX", "OperaGXStable"],
        ["arc"] = ["ArcBrowser"],
        ["zen"] = ["ZenBrowser"]
    };
    private const ushort VirtualShift = 0x10;
    private const ushort VirtualControl = 0x11;
    private const ushort VirtualAlt = 0x12;
    private const ushort VirtualLeftWindows = 0x5B;
    private const ushort VirtualRightWindows = 0x5C;
    private const uint ModifierAlt = 0x0001;
    private const uint ModifierControl = 0x0002;
    private const uint ModifierShift = 0x0004;
    private const uint ModifierNoRepeat = 0x4000;
    private const int HotkeyProbeId = 1;
    private const int ErrorHotkeyAlreadyRegistered = 1409;
    private const uint KeyboardInputType = 1;
    private const uint KeyUpFlag = 0x0002;

    private GlobalSystemMediaTransportControlsSessionManager? sessionManager;

    internal async Task<PauseResult> TryPauseAsync(
        Shortcut? shortcut,
        Func<AudioSnapshot> readSnapshot,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mediaResult = await TryMediaSessionAsync(cancellationToken).ConfigureAwait(false);
        if (mediaResult is not null)
        {
            return mediaResult.Value;
        }

        if (shortcut is null)
        {
            return new(false, "网易云的系统暂停当前不可用。可在网易云启用全局播放／暂停快捷键，并在 VideoFirst 中填写相同组合。");
        }

        if (!shortcut.Value.IsSupported)
        {
            return new(false, "请使用 Ctrl 加 Alt 或 Shift，再搭配字母、数字或功能键（F12 除外）。");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return TryShortcut(shortcut.Value, readSnapshot, cancellationToken, resuming: false);
    }

    internal async Task<PauseResult> TryResumeAsync(
        ResumeTarget target,
        Func<AudioSnapshot> readSnapshot,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (target.Session is { } session)
        {
            try
            {
                var playback = session.GetPlaybackInfo();
                if (playback.PlaybackStatus != PlaybackStatus.Paused || !playback.Controls.IsPlayEnabled ||
                    !CanResume(readSnapshot()))
                {
                    return new(false, "当前播放状态已变化，未恢复网易云。");
                }

                cancellationToken.ThrowIfCancellationRequested();
                var accepted = await session.TryPlayAsync()
                    .AsTask(cancellationToken)
                    .WaitAsync(MediaControlTimeout, cancellationToken)
                    .ConfigureAwait(false);
                return accepted
                    ? new(true, "已通过 Windows 媒体控制向网易云发送恢复播放。")
                    : new(false, "网易云未接受恢复播放指令。");
            }
            catch (Exception exception) when (IsMediaControlUnavailable(exception))
            {
                sessionManager = null;
                return new(false, "无法确认网易云是否恢复了播放，请查看播放器。");
            }
        }

        if (target.Shortcut is { IsSupported: true } shortcut)
        {
            return TryShortcut(shortcut, readSnapshot, cancellationToken, resuming: true);
        }

        return new(false, "本次暂停使用的网易云控制方式已不可用。");
    }

    internal async Task<bool> IsOtherMediaPlayingAsync(
        IReadOnlySet<string> observedAppNames,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (observedAppNames.Count == 0)
        {
            return false;
        }

        try
        {
            var manager = await GetSessionManagerAsync(cancellationToken).ConfigureAwait(false);
            foreach (var session in manager.GetSessions())
            {
                try
                {
                    if (MatchesObservedApp(session.SourceAppUserModelId, observedAppNames) &&
                        session.GetPlaybackInfo().PlaybackStatus is PlaybackStatus.Playing or PlaybackStatus.Changing)
                    {
                        return true;
                    }
                }
                catch (Exception exception) when (IsMediaControlUnavailable(exception))
                {
                    // An exited app may leave a stale session in the enumeration.
                }
            }
        }
        catch (Exception exception) when (IsMediaControlUnavailable(exception))
        {
            sessionManager = null;
        }

        return false;
    }

    private async Task<GlobalSystemMediaTransportControlsSessionManager> GetSessionManagerAsync(
        CancellationToken cancellationToken)
    {
        return sessionManager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync()
            .AsTask(cancellationToken)
            .WaitAsync(MediaControlTimeout, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<PauseResult?> TryMediaSessionAsync(CancellationToken cancellationToken)
    {
        GlobalSystemMediaTransportControlsSession? pausableSession = null;
        try
        {
            var manager = await GetSessionManagerAsync(cancellationToken).ConfigureAwait(false);

            var hasNetEaseSession = false;
            var allSessionsPausedOrStopped = true;
            foreach (var session in manager.GetSessions())
            {
                if (!IsNetEaseSource(session.SourceAppUserModelId))
                {
                    continue;
                }

                hasNetEaseSession = true;
                var playback = session.GetPlaybackInfo();
                if (playback.PlaybackStatus is not (PlaybackStatus.Paused or
                    PlaybackStatus.Stopped))
                {
                    allSessionsPausedOrStopped = false;
                }

                if (playback.PlaybackStatus == PlaybackStatus.Playing &&
                    playback.Controls.IsPauseEnabled)
                {
                    pausableSession = session;
                    break;
                }
            }

            if (pausableSession is null)
            {
                return hasNetEaseSession && allSessionsPausedOrStopped
                    ? new PauseResult(false, "网易云已暂停或停止。")
                    : null;
            }
        }
        catch (Exception exception) when (IsMediaControlUnavailable(exception))
        {
            sessionManager = null;
            return null;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var accepted = await pausableSession.TryPauseAsync()
                .AsTask(cancellationToken)
                .WaitAsync(MediaControlTimeout, cancellationToken)
                .ConfigureAwait(false);
            return accepted
                ? new PauseResult(true, "已通过 Windows 媒体控制向网易云发送暂停。", new(pausableSession, null))
                : null;
        }
        catch (Exception exception) when (IsMediaControlUnavailable(exception))
        {
            sessionManager = null;
            // A dispatched pause can complete after an error or timeout. Avoid a second command that toggles playback.
            return new(false, "无法确认网易云是否接收了暂停，请查看播放器。");
        }
    }

    private static bool IsNetEaseSource(string sourceId)
    {
        var executable = Path.GetFileName(sourceId);
        return string.Equals(executable, "cloudmusic.exe", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(executable, "cloudmusic", StringComparison.OrdinalIgnoreCase) ||
            (sourceId.Contains("NetEase", StringComparison.OrdinalIgnoreCase) &&
                sourceId.Contains("CloudMusic", StringComparison.OrdinalIgnoreCase));
    }

    private static bool MatchesObservedApp(string sourceId, IReadOnlySet<string> observedAppNames)
    {
        if (string.IsNullOrWhiteSpace(sourceId) || IsNetEaseSource(sourceId))
        {
            return false;
        }

        var identity = Path.GetFileName(sourceId);
        foreach (var appName in observedAppNames)
        {
            if (string.IsNullOrWhiteSpace(appName))
            {
                continue;
            }

            if (ContainsAppToken(identity, appName) ||
                (MediaSourceAliases.TryGetValue(appName, out var aliases) &&
                    aliases.Any(alias => ContainsAppToken(identity, alias))))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsAppToken(string identity, string appName)
    {
        for (var start = 0; start < identity.Length;)
        {
            var index = identity.IndexOf(appName, start, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                break;
            }

            var end = index + appName.Length;
            if ((index == 0 || IsAppIdSeparator(identity[index - 1])) &&
                (end == identity.Length || IsAppIdSeparator(identity[end])))
            {
                return true;
            }

            start = index + 1;
        }

        return false;
    }

    private static bool IsAppIdSeparator(char character) =>
        character is '.' or '_' or '!' or '-' || char.IsWhiteSpace(character);

    private static bool IsMediaControlUnavailable(Exception exception) =>
        exception is COMException or InvalidOperationException or UnauthorizedAccessException or TimeoutException;

    private static bool CanResume(AudioSnapshot audio) =>
        audio.NetEaseRunning && !audio.NetEaseAudible && !audio.OtherAppAudible;

    private static PauseResult TryShortcut(
        Shortcut shortcut,
        Func<AudioSnapshot> readSnapshot,
        CancellationToken cancellationToken,
        bool resuming)
    {
        var modifiers = (shortcut.Control ? ModifierControl : 0) |
            (shortcut.Alt ? ModifierAlt : 0) | (shortcut.Shift ? ModifierShift : 0);
        if (RegisterHotKey(nint.Zero, HotkeyProbeId, modifiers | ModifierNoRepeat, (uint)shortcut.Key))
        {
            UnregisterHotKey(nint.Zero, HotkeyProbeId);
            return new(false, $"Windows 尚未注册 {shortcut}。请在网易云中开启全局快捷键并设置为这个组合。");
        }

        if (Marshal.GetLastWin32Error() != ErrorHotkeyAlreadyRegistered)
        {
            return new(false, "暂时无法核对全局快捷键，请检查网易云的快捷键设置。");
        }

        var audio = readSnapshot();
        if (resuming && !CanResume(audio))
        {
            return new(false, "当前播放状态已变化，未恢复网易云。");
        }

        if (!resuming && (!audio.NetEaseRunning || !audio.NetEaseAudible))
        {
            return new(false, "当前未检测到网易云出声，快捷键未触发。");
        }

        if (IsKeyDown(VirtualControl) || IsKeyDown(VirtualAlt) || IsKeyDown(VirtualShift) ||
            IsKeyDown(VirtualLeftWindows) || IsKeyDown(VirtualRightWindows) || IsKeyDown((ushort)shortcut.Key))
        {
            return new(false, "检测到修饰键或快捷键正被按住，本次未触发。");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var keys = new List<ushort>(4);
        if (shortcut.Control) keys.Add(VirtualControl);
        if (shortcut.Alt) keys.Add(VirtualAlt);
        if (shortcut.Shift) keys.Add(VirtualShift);
        keys.Add((ushort)shortcut.Key);

        var events = new Input[keys.Count * 2];
        for (var index = 0; index < keys.Count; index++)
        {
            events[index] = Input.ForKey(keys[index], keyUp: false);
            events[events.Length - 1 - index] = Input.ForKey(keys[index], keyUp: true);
        }

        var sent = (int)SendInput((uint)events.Length, events, Marshal.SizeOf<Input>());
        if (sent == events.Length)
        {
            return resuming
                ? new(true, $"已通过网易云快捷键 {shortcut} 发送恢复播放。")
                : new(true, $"已发送网易云播放／暂停快捷键 {shortcut}。", new(null, shortcut));
        }

        if (sent > 0)
        {
            var heldCount = Math.Min(sent, events.Length - sent);
            var releases = new Input[heldCount];
            for (var index = 0; index < heldCount; index++)
            {
                releases[index] = Input.ForKey(keys[heldCount - index - 1], keyUp: true);
            }

            SendInput((uint)releases.Length, releases, Marshal.SizeOf<Input>());
        }

        return new(false, "Windows 未完整接收快捷键，请确认网易云与 VideoFirst 以相同权限运行。");
    }

    private static bool IsKeyDown(ushort key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Data;

        internal static Input ForKey(ushort key, bool keyUp) => new()
        {
            Type = KeyboardInputType,
            Data = new InputUnion { Keyboard = new KeyboardInput { VirtualKey = key, Flags = keyUp ? KeyUpFlag : 0 } }
        };
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    // INPUT uses a union sized to its largest member, even for keyboard events.
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, [In] Input[] inputs, int inputSize);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint window, int id);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);
}
