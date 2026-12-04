using System.Windows;
using System.Windows.Automation;

namespace Branchline.Windows;

public partial class MainWindow
{
    private AppRelease? availableRelease;
    private string? pendingReleaseStage;
    private DateTimeOffset lastReleaseCheck = DateTimeOffset.MinValue;

    internal async void StartReleaseCheck()
    {
        if (DateTimeOffset.UtcNow - lastReleaseCheck < TimeSpan.FromMinutes(45)) return;
        lastReleaseCheck = DateTimeOffset.UtcNow;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            if (closing) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            availableRelease = await AppUpdater.CheckAsync(timeout.Token);
            if (availableRelease is { } release && !closing)
            {
                string label = $"Update Branchline to {release.Version}";
                AutomationProperties.SetName(ReleaseUpdateButton, label);
                ReleaseUpdateButton.ToolTip = label;
                ReleaseUpdateButton.Visibility = Visibility.Visible;
            }
        }
        catch (Exception) { /* GitHub may be temporarily offline. */ }
    }

    private async void InstallReleaseUpdate(object sender, RoutedEventArgs e)
    {
        if (availableRelease is not { } release || closing) return;
        if (operation is not null)
        {
            SetStatus("Finish the Git operation before restarting Branchline.");
            return;
        }
        ReleaseUpdateButton.IsEnabled = false;
        string? staged = null;
        try
        {
            SetStatus($"Downloading Branchline {release.Version}…");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            IProgress<int> progress = new Progress<int>(value =>
            {
                if (!closing) SetStatus($"Downloading Branchline {release.Version} · {value}%");
            });
            staged = await Task.Run(() => AppUpdater.StageAsync(release, progress, timeout.Token));
            if (closing || operation is not null) throw new InvalidOperationException("Finish the Git operation and try the update again.");
            if (!await SaveCurrentAsync()) throw new InvalidOperationException("Save your changes before restarting Branchline.");
            pendingReleaseStage = staged;
            staged = null;
            Close();
        }
        catch (Exception ex)
        {
            ReportUpdateFailure(ex.Message);
            if (staged is not null) _ = Task.Run(() => AppUpdater.CleanStage(staged));
        }
        finally { ReleaseUpdateButton.IsEnabled = true; }
    }

    internal void ReportUpdateFailure(string message) => SetStatus(message);

    private bool PrepareReleaseHandoff()
    {
        if (pendingReleaseStage is not { } stage) return true;
        pendingReleaseStage = null;
        try
        {
            AppUpdater.Launch(stage);
            return true;
        }
        catch (Exception ex)
        {
            ReportUpdateFailure(ex.Message);
            _ = Task.Run(() => AppUpdater.CleanStage(stage));
            return false;
        }
    }

    private void CancelReleaseHandoff()
    {
        if (pendingReleaseStage is not { } stage) return;
        pendingReleaseStage = null;
        _ = Task.Run(() => AppUpdater.CleanStage(stage));
    }
}
