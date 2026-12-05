using System.IO;
using System.Windows;

namespace Soop;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--verify-bundle", var directory])
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            VerifyBundleAsync(directory);
            return;
        }
        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    private async void VerifyBundleAsync(string directory)
    {
        try
        {
            directory = Path.GetFullPath(directory);
            MediaTools tools = await Task.Run(() => EmbeddedTools.ExtractTo(Path.Combine(directory, "media-tools")));
            string original = Path.Combine(directory, "local.m3u8");
            string output = Path.Combine(directory, "verified.mp4");
            await tools.RemuxAsync(original, output, CancellationToken.None);
            var size = await tools.VerifyAsync(output, 6, true, CancellationToken.None);
            await File.WriteAllTextAsync(Path.Combine(directory, "bundle-result.txt"), $"{size.Width}x{size.Height}");
            Shutdown(0);
        }
        catch (Exception e)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "bundle-result.txt"), e.GetType().Name + ": " + e.Message);
            Shutdown(1);
        }
    }
}

