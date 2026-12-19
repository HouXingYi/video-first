using System.Drawing;

namespace VideoFirst;

internal sealed class VideoFirstForm : Form
{
    private static readonly ModifierChoice[] Modifiers =
    [
        new("Ctrl + Alt", Alt: true, Shift: false),
        new("Ctrl + Shift", Alt: false, Shift: true),
        new("Ctrl + Alt + Shift", Alt: true, Shift: true)
    ];

    private static readonly KeyChoice[] ShortcutKeys =
    [
        .. Enumerable.Range((int)Keys.A, 26).Select(key => new KeyChoice(((Keys)key).ToString(), (Keys)key)),
        .. Enumerable.Range((int)Keys.D0, 10).Select((key, digit) => new KeyChoice(digit.ToString(), (Keys)key)),
        .. Enumerable.Range((int)Keys.F1, 24).Where(key => key != (int)Keys.F12)
            .Select(key => new KeyChoice(((Keys)key).ToString(), (Keys)key))
    ];

    private readonly CheckBox enabled = new() { Text = "启用自动暂停", AutoSize = true };
    private readonly CheckBox autoResume = new() { Text = "其他应用停止出声后自动恢复网易云", AutoSize = true };
    private readonly ToolTip autoResumeTip = new();
    private readonly CheckBox useShortcut = new() { Text = "启用网易云全局快捷键作为备用", AutoSize = true };
    private readonly ComboBox modifierChoice = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 142 };
    private readonly ComboBox keyChoice = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 70 };
    private readonly Button testPause = new() { Text = "测试暂停网易云", AutoSize = true };
    private readonly Label listening = new() { AutoSize = true };
    private readonly Label lastAction = new() { AutoSize = true, MaximumSize = new Size(480, 0) };
    private readonly Label saveFeedback = new() { AutoSize = true, MaximumSize = new Size(480, 0) };
    private readonly Icon windowIcon;
    private readonly Icon trayIcon;
    private readonly NotifyIcon tray;
    private readonly ToolStripMenuItem trayEnabled = new("启用自动暂停");
    private readonly MonitorLoop monitor;
    private readonly System.Windows.Forms.Timer statusTimer = new() { Interval = 200 };
    private volatile VideoFirstSettings settings = VideoFirstSettings.Load();
    private bool exiting;
    private bool resourcesDisposed;

    internal VideoFirstForm()
    {
        Text = "VideoFirst";
        using (var iconStream = typeof(VideoFirstForm).Assembly.GetManifestResourceStream("VideoFirst.AppIcon.ico")
            ?? throw new InvalidOperationException("The VideoFirst icon resource is missing."))
        {
            windowIcon = new Icon(iconStream, SystemInformation.IconSize);
            trayIcon = new Icon(windowIcon, SystemInformation.SmallIconSize);
        }
        Icon = windowIcon;
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(505, 393);
        ClientSize = new Size(525, 371);

        enabled.Checked = settings.Enabled;
        autoResume.Checked = settings.AutoResume;
        autoResume.AccessibleDescription = "仅恢复由 VideoFirst 自动暂停的网易云。其他应用都无声约 3 秒后，才会尝试恢复。";
        autoResumeTip.SetToolTip(autoResume, autoResume.AccessibleDescription);
        useShortcut.Checked = settings.UseNetEaseShortcut;
        modifierChoice.Items.AddRange(Modifiers);
        keyChoice.Items.AddRange(ShortcutKeys);
        var modifierIndex = Array.FindIndex(Modifiers, choice => choice.Alt == settings.Alt && choice.Shift == settings.Shift);
        var keyIndex = Array.FindIndex(ShortcutKeys, choice => choice.Key == settings.Key);
        modifierChoice.SelectedIndex = modifierIndex < 0 ? 0 : modifierIndex;
        keyChoice.SelectedIndex = keyIndex < 0 ? Array.FindIndex(ShortcutKeys, choice => choice.Key == Keys.P) : keyIndex;

        Controls.Add(BuildLayout());
        monitor = new MonitorLoop(() => settings);

        var trayMenu = new ContextMenuStrip();
        trayMenu.Items.Add("打开 VideoFirst", null, (_, _) => ShowWindow());
        trayMenu.Items.Add(trayEnabled);
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("退出", null, (_, _) =>
        {
            exiting = true;
            Close();
        });
        trayEnabled.Checked = enabled.Checked;
        trayEnabled.Click += (_, _) => enabled.Checked = !enabled.Checked;

        tray = new NotifyIcon
        {
            Icon = trayIcon,
            Text = "VideoFirst",
            ContextMenuStrip = trayMenu,
            Visible = true
        };
        tray.DoubleClick += (_, _) => ShowWindow();

        enabled.CheckedChanged += (_, _) => SaveSettings();
        autoResume.CheckedChanged += (_, _) => SaveSettings();
        useShortcut.CheckedChanged += (_, _) => SaveSettings();
        modifierChoice.SelectedIndexChanged += (_, _) => SaveSettings();
        keyChoice.SelectedIndexChanged += (_, _) => SaveSettings();
        testPause.Click += (_, _) => monitor.TestPause();
        statusTimer.Tick += (_, _) => RefreshStatus();
        UpdateOptionControls();
        RefreshStatus();
    }

    private Control BuildLayout()
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            Padding = new Padding(20),
            ColumnCount = 1
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.Controls.Add(new Label
        {
            Text = "其他应用出声时暂停网易云音乐",
            AutoSize = true,
            Font = new Font(Font.FontFamily, 13, FontStyle.Bold),
            Margin = new Padding(3, 3, 3, 10)
        });
        layout.Controls.Add(enabled);
        layout.Controls.Add(autoResume);
        layout.Controls.Add(listening);
        layout.Controls.Add(lastAction);
        layout.Controls.Add(useShortcut);

        useShortcut.Margin = new Padding(3, 15, 3, 3);
        var shortcutRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        shortcutRow.Controls.Add(new Label
        {
            Text = "播放／暂停键",
            AutoSize = true,
            Margin = new Padding(3, 8, 8, 0)
        });
        shortcutRow.Controls.Add(modifierChoice);
        shortcutRow.Controls.Add(keyChoice);
        layout.Controls.Add(shortcutRow);

        layout.Controls.Add(new Label
        {
            Text = "如果 Windows 暂停不可用，请在网易云「设置 → 快捷键」开启全局快捷键，并在这里填写相同组合。",
            AutoSize = true,
            MaximumSize = new Size(480, 0),
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(3, 6, 3, 6)
        });

        var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        var hide = new Button { Text = "隐藏到托盘", AutoSize = true };
        hide.Click += (_, _) => Hide();
        actions.Controls.Add(testPause);
        actions.Controls.Add(hide);
        layout.Controls.Add(actions);
        layout.Controls.Add(saveFeedback);
        return layout;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        monitor.Start();
        statusTimer.Start();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
        }

        base.OnFormClosing(e);
    }

    private void SaveSettings()
    {
        if (modifierChoice.SelectedItem is not ModifierChoice modifier || keyChoice.SelectedItem is not KeyChoice key)
        {
            return;
        }

        settings = new(enabled.Checked, useShortcut.Checked, key.Key, true, modifier.Alt, modifier.Shift,
            autoResume.Checked);
        trayEnabled.Checked = settings.Enabled;
        UpdateOptionControls();

        try
        {
            settings.Save();
            saveFeedback.Text = "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            saveFeedback.Text = "设置已在本次运行中生效，但写入设置文件失败。";
        }
    }

    private void UpdateOptionControls()
    {
        autoResume.Enabled = enabled.Checked;
        modifierChoice.Enabled = useShortcut.Checked;
        keyChoice.Enabled = useShortcut.Checked;
    }

    private void RefreshStatus()
    {
        var current = monitor.Status;
        listening.Text = current.Listening;
        lastAction.Text = current.LastAction;
        testPause.Enabled = !current.Testing;
        tray.Text = settings.Enabled ? "VideoFirst · 监测中" : "VideoFirst · 已停用";
    }

    private void ShowWindow()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !resourcesDisposed)
        {
            resourcesDisposed = true;
            statusTimer.Dispose();
            autoResumeTip.Dispose();
            tray.Visible = false;
            tray.ContextMenuStrip?.Dispose();
            tray.Dispose();
            monitor.Dispose();
            Icon = null;
            trayIcon.Dispose();
            windowIcon.Dispose();
        }

        base.Dispose(disposing);
    }

    private sealed record ModifierChoice(string Label, bool Alt, bool Shift)
    {
        public override string ToString() => Label;
    }

    private sealed record KeyChoice(string Label, Keys Key)
    {
        public override string ToString() => Label;
    }
}
