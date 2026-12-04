using System.IO;
using System.Windows;

namespace Branchline.Windows;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--verify-update-package", var archive])
        {
            try { AppUpdater.VerifyPackage(archive); Shutdown(0); }
            catch (Exception ex) { Console.Error.WriteLine(ex); Shutdown(1); }
            return;
        }
        if (e.Args.Length == 2 && e.Args[0] == "--apply-release" && int.TryParse(e.Args[1], out int previousProcess))
        {
            Shutdown(await AppUpdater.ApplyAsync(previousProcess));
            return;
        }
        bool smoke = e.Args.Length >= 3 && e.Args[0] == "--smoke-test";
        var window = new MainWindow(smoke);
        MainWindow = window;
        window.Show();
        if (smoke)
        {
            try
            {
                await window.RunSmokeAsync(e.Args[1], e.Args[2], e.Args.ElementAtOrDefault(3), e.Args.ElementAtOrDefault(4) == "large");
                Shutdown(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(e.Args[2], ex.ToString());
                Shutdown(1);
            }
            return;
        }
        if (e.Args.Length == 2 && e.Args[0] == "--finish-release")
        {
            await window.RestoreAsync();
            try { AppUpdater.MarkReady(e.Args[1]); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { window.ReportUpdateFailure(ex.Message); }
        }
        else
        {
            if (e.Args.Length == 0 || e.Args[0] == "--update-failed") await window.RestoreAsync();
            else await window.OpenPathsAsync(e.Args.Where(Directory.Exists));
            if (e.Args is ["--update-failed"]) window.ReportUpdateFailure("The update could not be installed. The previous version reopened.");
            _ = Task.Run(AppUpdater.CleanCompletedUpdates);
        }
        window.StartReleaseCheck();
    }
}
