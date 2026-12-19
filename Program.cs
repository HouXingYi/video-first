namespace VideoFirst;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        using var instance = new Mutex(true, @"Local\VideoFirst.SingleInstance", out var firstInstance);
        if (!firstInstance)
        {
            MessageBox.Show("VideoFirst 已在任务栏通知区域运行。", "VideoFirst",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        Application.Run(new VideoFirstForm());
    }
}
