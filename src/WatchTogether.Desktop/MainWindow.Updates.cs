using Avalonia.Controls;
using Avalonia.Threading;

namespace WatchTogether.Desktop;

public partial class MainWindow
{
    private UpdateRelease? startupUpdate;

    private void SetupUpdates()
    {
        // ConfigureSmoke disables history before the preferences are initialized.
        if (!settingsEnabled || unsupportedVersion || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"))) return;
        Opened += (_, _) => Dispatcher.UIThread.Post(CheckOnStartup, DispatcherPriority.Background);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty) RefreshUpdateBanner();
        };
        DownloadUpdate.Click += async (_, _) =>
        {
            if (startupUpdate != null && !await UpdateChecker.DownloadAsync(this, startupUpdate))
                Notice("Couldn't open the release page");
        };
        DismissUpdate.Click += (_, _) =>
        {
            if (startupUpdate == null) return;
            SaveSettings(prefs with { DismissedUpdateVersion = startupUpdate.Version });
            RefreshUpdateBanner();
        };
    }

    private async void CheckOnStartup()
    {
        var now = DateTimeOffset.UtcNow;
        if (closed || !UpdateChecker.Due(prefs, now)) return;
        SaveSettings(prefs with { LastUpdateCheckUtc = now });
        try
        {
            startupUpdate = await UpdateChecker.CheckAsync();
            if (!closed) RefreshUpdateBanner();
        }
        catch (Exception) { /* Offline or unavailable. Only manual checks report errors. */ }
    }

    private void RefreshUpdateBanner()
    {
        if (startupUpdate == null) return;
        UpdateMessage.Text = $"Watch Together v{startupUpdate.Version} is available";
        UpdateBanner.IsVisible = WindowState != WindowState.FullScreen && !minimal &&
            prefs.CheckForUpdatesOnStartup && prefs.DismissedUpdateVersion != startupUpdate.Version;
    }
}
