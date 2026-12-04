using System.IO;
using System.Windows;

namespace Branchline.Windows;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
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
        if (e.Args.Length > 0) await window.OpenPathsAsync(e.Args.Where(Directory.Exists));
        else await window.RestoreAsync();
    }
}
