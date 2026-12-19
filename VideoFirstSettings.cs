using System.Text.Json;

namespace VideoFirst;

internal sealed record VideoFirstSettings(
    bool Enabled,
    bool UseNetEaseShortcut,
    Keys Key,
    bool Control,
    bool Alt,
    bool Shift,
    bool AutoResume = false)
{
    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "VideoFirst", "settings.json");

    internal static VideoFirstSettings Default { get; } =
        new(true, false, Keys.P, true, true, false);

    internal Shortcut? Shortcut => UseNetEaseShortcut
        ? new Shortcut(Key, Control, Alt, Shift)
        : null;

    internal static VideoFirstSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var saved = JsonSerializer.Deserialize<VideoFirstSettings>(File.ReadAllText(SettingsPath));
                if (saved is not null)
                {
                    return saved;
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // A missing or unreadable preference file must not prevent the tray app from opening.
        }

        return Default;
    }

    internal void Save()
    {
        var path = SettingsPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var pendingPath = path + ".tmp";
        File.WriteAllText(pendingPath, JsonSerializer.Serialize(this));
        File.Move(pendingPath, path, overwrite: true);
    }
}

