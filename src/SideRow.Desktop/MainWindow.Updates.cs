using Avalonia.Controls;
using Avalonia.Threading;

namespace SideRow.Desktop;

public partial class MainWindow
{
    private enum UpdateBannerState
    {
        Available,
        ConfirmRoom,
        ConfirmRoomBeforeRestart,
        Downloading,
        Verifying,
        Applying,
        RevealedInFinder,
        Error
    }

    private UpdateRelease? startupUpdate;
    private UpdateInstallPlan? updatePlan;
    private UpdateBannerState updateState = UpdateBannerState.Available;
    private string updateStatusMessage = "";
    private double updatePercent;
    private bool updateIndeterminate;
    private bool manualUpdateCheck;
    private CancellationTokenSource? updateCts;
    private PreparedUpdate? pendingPreparedUpdate;

    private bool IsUpdateBusy => updateState is UpdateBannerState.Downloading or UpdateBannerState.Verifying or UpdateBannerState.Applying;

    private void SetupUpdates()
    {
        // ConfigureSmoke disables history before the preferences are initialized.
        if (!settingsEnabled || unsupportedVersion || StorePackage.IsPackaged || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"))) return;
        _ = Task.Run(() => UpdateInstaller.CleanupStaleStaging());
        Opened += (_, _) => Dispatcher.UIThread.Post(CheckOnStartup, DispatcherPriority.Background);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty) RefreshUpdateBanner();
        };
        UpdatePrimaryButton.Click += async (_, _) =>
        {
            if (startupUpdate == null || IsUpdateBusy) return;
            switch (updateState)
            {
                case UpdateBannerState.Available:
                    if (updatePlan?.CanAutoUpdate != true)
                        await OpenUpdateReleasePageAsync();
                    else if (peer != null)
                    {
                        updateState = UpdateBannerState.ConfirmRoom;
                        RefreshUpdateBanner();
                    }
                    else
                        await BeginUpdateDownloadAsync(confirmedRoomDisconnect: false);
                    break;
                case UpdateBannerState.ConfirmRoom:
                    await BeginUpdateDownloadAsync(confirmedRoomDisconnect: true);
                    break;
                case UpdateBannerState.ConfirmRoomBeforeRestart:
                    await ApplyPreparedUpdateAndExitAsync();
                    break;
                case UpdateBannerState.Error:
                    if (updatePlan?.CanAutoUpdate == true)
                    {
                        if (peer != null)
                        {
                            updateState = UpdateBannerState.ConfirmRoom;
                            RefreshUpdateBanner();
                        }
                        else
                            await BeginUpdateDownloadAsync(confirmedRoomDisconnect: false);
                    }
                    break;
            }
        };
        UpdateNotesButton.Click += async (_, _) => await OpenUpdateReleasePageAsync();
        UpdateCancelButton.Click += (_, _) =>
        {
            switch (updateState)
            {
                case UpdateBannerState.ConfirmRoom:
                    updateState = UpdateBannerState.Available;
                    RefreshUpdateBanner();
                    break;
                case UpdateBannerState.ConfirmRoomBeforeRestart:
                    UpdateInstaller.CleanupPreparedUpdate(pendingPreparedUpdate);
                    pendingPreparedUpdate = null;
                    updateState = UpdateBannerState.Available;
                    RefreshUpdateBanner();
                    break;
                case UpdateBannerState.Downloading:
                    updateCts?.Cancel();
                    break;
            }
        };
        DismissUpdate.Click += (_, _) =>
        {
            if (startupUpdate == null || IsUpdateBusy) return;
            manualUpdateCheck = false;
            updateState = UpdateBannerState.Available;
            SaveSettings(prefs with { DismissedUpdateVersion = startupUpdate.Version });
            RefreshUpdateBanner();
        };
    }

    private async Task OpenUpdateReleasePageAsync()
    {
        if (startupUpdate != null && !await UpdateChecker.DownloadAsync(this, startupUpdate))
            Notice(T("updater.openReleaseFailed"));
    }

    private async void CheckOnStartup()
    {
        var now = DateTimeOffset.UtcNow;
        if (closed || StorePackage.IsPackaged || !UpdateChecker.Due(prefs, now)) return;
        SaveSettings(prefs with { LastUpdateCheckUtc = now });
        try
        {
            var found = await UpdateChecker.CheckAsync();
            if (closed) return;
            startupUpdate = found;
            updatePlan = found != null ? UpdateInstaller.ResolvePlan(found) : null;
            updateState = UpdateBannerState.Available;
            RefreshUpdateBanner();
        }
        catch (Exception) { /* Offline or unavailable. Only manual checks report errors. */ }
    }

    internal void OnManualUpdateFound(UpdateRelease release)
    {
        if (closed || StorePackage.IsPackaged) return;
        startupUpdate = release;
        updatePlan = UpdateInstaller.ResolvePlan(release);
        manualUpdateCheck = true;
        if (!IsUpdateBusy)
            updateState = UpdateBannerState.Available;
        var dismissed = prefs.DismissedUpdateVersion == release.Version ? "" : prefs.DismissedUpdateVersion;
        SaveSettings(prefs with { LastUpdateCheckUtc = DateTimeOffset.UtcNow, DismissedUpdateVersion = dismissed });
        RefreshUpdateBanner();
    }

    internal void StartUpdateFromPreferences(UpdateRelease release)
    {
        if (StorePackage.IsPackaged) return;
        OnManualUpdateFound(release);
        if (closed || IsUpdateBusy || updatePlan?.CanAutoUpdate != true) return;
        if (peer != null)
        {
            updateState = UpdateBannerState.ConfirmRoom;
            RefreshUpdateBanner();
        }
        else
        {
            _ = BeginUpdateDownloadAsync(confirmedRoomDisconnect: false);
        }
    }

    private void CancelPendingUpdate() => updateCts?.Cancel();

    private async Task BeginUpdateDownloadAsync(bool confirmedRoomDisconnect)
    {
        if (IsUpdateBusy || closed || startupUpdate == null || updatePlan is not { CanAutoUpdate: true } plan)
            return;

        var release = startupUpdate;
        var cts = new CancellationTokenSource();
        updateCts = cts;
        updateState = UpdateBannerState.Downloading;
        updateStatusMessage = T("updater.downloading", ("version", release.Version));
        updatePercent = 0;
        updateIndeterminate = true;
        RefreshUpdateBanner();

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (closed || updateState != UpdateBannerState.Downloading || updateCts != cts) return;
                var downloadedMb = p.BytesReceived / 1_048_576d;
                if (p.TotalBytes is > 0 and var total)
                {
                    var totalMb = total / 1_048_576d;
                    var percent = Math.Clamp((int)Math.Round(p.BytesReceived * 100d / total), 0, 100);
                    updatePercent = percent;
                    updateIndeterminate = false;
                    updateStatusMessage = T("updater.downloadingProgress", ("version", release.Version), ("percent", percent), ("done", $"{downloadedMb:0.0}"), ("total", $"{totalMb:0.0}"));
                }
                else
                {
                    updateIndeterminate = true;
                    updateStatusMessage = T("updater.downloadingUnknown", ("version", release.Version), ("done", $"{downloadedMb:0.0}"));
                }
                RefreshUpdateBanner();
            });
        });

        try
        {
            var (stagingDir, packagePath) = await UpdateInstaller.DownloadAndVerifyAsync(
                release,
                plan,
                progress,
                cts.Token,
                onVerifying: () => Dispatcher.UIThread.Post(() =>
                {
                    if (closed || updateCts != cts) return;
                    updateState = UpdateBannerState.Verifying;
                    updateIndeterminate = true;
                    updateStatusMessage = T("updater.verifying");
                    RefreshUpdateBanner();
                }));

            if (closed)
            {
                UpdateInstaller.CleanupStaleStaging();
                return;
            }

            updateState = UpdateBannerState.Verifying;
            updateIndeterminate = true;
            updateStatusMessage = T("updater.verifying");
            RefreshUpdateBanner();

            var prepared = await UpdateInstaller.PrepareAsync(plan, release.Version, stagingDir, packagePath, cts.Token);
            if (closed)
            {
                UpdateInstaller.CleanupPreparedUpdate(prepared);
                return;
            }

            pendingPreparedUpdate = prepared;
            if (prepared.Kind is UpdateInstallKind.MacAppBundleReadOnly or UpdateInstallKind.LinuxAppImageReadOnly)
            {
                var revealTarget = prepared.ExtractedDirectory ?? prepared.PackagePath;
                PlatformFiles.RevealInFileManager(revealTarget);
                updateState = UpdateBannerState.RevealedInFinder;
                updateStatusMessage = prepared.Kind == UpdateInstallKind.LinuxAppImageReadOnly
                    ? Localization.Loc.Instance.Format("updater.linuxRevealed", ("version", release.Version))
                    : Localization.Loc.Instance.Format("updater.macRevealedInFinder", ("version", release.Version));
                pendingPreparedUpdate = null;
                RefreshUpdateBanner();
                return;
            }
            if (peer != null && !confirmedRoomDisconnect)
            {
                updateState = UpdateBannerState.ConfirmRoomBeforeRestart;
                RefreshUpdateBanner();
                return;
            }

            await ApplyPreparedUpdateAndExitAsync();
        }
        catch (OperationCanceledException)
        {
            if (closed) return;
            updateState = UpdateBannerState.Available;
            updateStatusMessage = "";
            RefreshUpdateBanner();
        }
        catch (UpdateChecksumException ex)
        {
            if (closed) return;
            updateState = UpdateBannerState.Error;
            updateStatusMessage = ex.Message;
            RefreshUpdateBanner();
        }
        catch (HttpRequestException ex)
        {
            if (closed) return;
            updateState = UpdateBannerState.Error;
            updateStatusMessage = T("updater.downloadFailed", ("error", ErrorText.DescribeDownload(ex)));
            RefreshUpdateBanner();
        }
        catch (Exception)
        {
            if (closed) return;
            updateState = UpdateBannerState.Error;
            updateStatusMessage = T("updater.failedAuto");
            RefreshUpdateBanner();
        }
        finally
        {
            if (updateCts == cts)
                updateCts = null;
            cts.Dispose();
        }
    }

    private async Task ApplyPreparedUpdateAndExitAsync()
    {
        if (closed || pendingPreparedUpdate == null) return;

        var prepared = pendingPreparedUpdate;
        updateState = UpdateBannerState.Applying;
        updateIndeterminate = true;
        updateStatusMessage = T("updater.applying");
        RefreshUpdateBanner();

        var launched = await UpdateInstaller.ExecuteInstallHandoffAsync(
            prepareForExitAsync: async () =>
            {
                CancelAutoCrop();
                EndUpload();
                SavePlayback();
                CaptureWindowPlacement();
                FlushSettingsSave(force: true);
                pulse.Stop();
                hashing?.Cancel();
                indexCancel.Cancel();
                browser.Cancel();
                if (settingsEnabled) MediaIdentity.Save(IndexPath);
                await DisposeDiscordPresenceAsync();
                SubbsClient.TerminateAllActive();
                peer?.Dispose();
                peer = null;
                await Task.Yield();
                await Task.Run(player.Stop);
                ReleasePlaybackMedia(player);
                await browser.StopParser();
                Video.MediaPlayer = null;
                App.ReleaseInstanceMutex();
            },
            launchInstaller: () => UpdateInstaller.LaunchPreparedUpdate(prepared),
            onLaunchFailed: () =>
            {
                App.AcquireInstanceMutex();
                pendingPreparedUpdate = null;
                UpdateInstaller.CleanupPreparedUpdate(prepared);
                SetLoaded(false);
                Video.IsVisible = false;
                EmptyState.IsVisible = true;
                updateState = UpdateBannerState.Error;
                updateStatusMessage = T("updater.failedAuto");
                RefreshUpdateBanner();
            });

        if (!launched) return;

        pendingPreparedUpdate = null;
        Close();
    }

    private void RefreshUpdateBanner()
    {
        if (StorePackage.IsPackaged || startupUpdate == null)
        {
            UpdateBanner.IsVisible = false;
            return;
        }

        var canAuto = updatePlan?.CanAutoUpdate == true;
        var version = startupUpdate.Version;

        switch (updateState)
        {
            case UpdateBannerState.Available:
                UpdateMessage.Text = Localization.Loc.Instance.Format("updater.available", ("version", version));
                UpdateSubtext.Text = updatePlan?.Subtext ?? "";
                UpdateSubtext.IsVisible = !string.IsNullOrEmpty(UpdateSubtext.Text);
                UpdateProgress.IsVisible = false;
                UpdatePrimaryButton.Content = canAuto ? Localization.Loc.Instance["updater.updateNow"] : Localization.Loc.Instance["updater.openRelease"];
                UpdatePrimaryButton.IsVisible = true;
                UpdatePrimaryButton.IsEnabled = true;
                UpdateNotesButton.Content = Localization.Loc.Instance["updater.releaseNotes"];
                UpdateNotesButton.IsVisible = true;
                UpdateNotesButton.IsEnabled = true;
                UpdateCancelButton.IsVisible = false;
                DismissUpdate.IsVisible = true;
                DismissUpdate.IsEnabled = true;
                break;

            case UpdateBannerState.ConfirmRoom:
                UpdateMessage.Text = Localization.Loc.Instance.Format("updater.confirmRoom", ("version", version));
                UpdateSubtext.Text = Localization.Loc.Instance["updater.confirmRoomSubtext"];
                UpdateSubtext.IsVisible = true;
                UpdateProgress.IsVisible = false;
                UpdatePrimaryButton.Content = Localization.Loc.Instance["updater.disconnectUpdate"];
                UpdatePrimaryButton.IsVisible = true;
                UpdatePrimaryButton.IsEnabled = true;
                UpdateNotesButton.IsVisible = false;
                UpdateCancelButton.Content = Localization.Loc.Instance["app.cancel"];
                UpdateCancelButton.IsVisible = true;
                UpdateCancelButton.IsEnabled = true;
                DismissUpdate.IsVisible = false;
                break;

            case UpdateBannerState.ConfirmRoomBeforeRestart:
                UpdateMessage.Text = Localization.Loc.Instance.Format("updater.confirmRoomBeforeRestart", ("version", version));
                UpdateSubtext.Text = Localization.Loc.Instance["updater.confirmRoomSubtext"];
                UpdateSubtext.IsVisible = true;
                UpdateProgress.IsVisible = false;
                UpdatePrimaryButton.Content = Localization.Loc.Instance["updater.disconnectRestart"];
                UpdatePrimaryButton.IsVisible = true;
                UpdatePrimaryButton.IsEnabled = true;
                UpdateNotesButton.IsVisible = false;
                UpdateCancelButton.Content = Localization.Loc.Instance["app.cancel"];
                UpdateCancelButton.IsVisible = true;
                UpdateCancelButton.IsEnabled = true;
                DismissUpdate.IsVisible = false;
                break;

            case UpdateBannerState.Downloading:
                UpdateMessage.Text = updateStatusMessage;
                UpdateSubtext.IsVisible = false;
                UpdateProgress.IsVisible = true;
                UpdateProgress.IsIndeterminate = updateIndeterminate;
                UpdateProgress.Value = updatePercent;
                UpdatePrimaryButton.IsVisible = false;
                UpdateNotesButton.IsVisible = false;
                UpdateCancelButton.Content = Localization.Loc.Instance["app.cancel"];
                UpdateCancelButton.IsVisible = true;
                UpdateCancelButton.IsEnabled = true;
                DismissUpdate.IsVisible = false;
                break;

            case UpdateBannerState.Verifying:
                UpdateMessage.Text = Localization.Loc.Instance["updater.verifying"];
                UpdateSubtext.IsVisible = false;
                UpdateProgress.IsVisible = true;
                UpdateProgress.IsIndeterminate = true;
                UpdatePrimaryButton.IsVisible = false;
                UpdateNotesButton.IsVisible = false;
                UpdateCancelButton.IsVisible = false;
                DismissUpdate.IsVisible = false;
                break;

            case UpdateBannerState.Applying:
                UpdateMessage.Text = Localization.Loc.Instance["updater.applying"];
                UpdateSubtext.IsVisible = false;
                UpdateProgress.IsVisible = true;
                UpdateProgress.IsIndeterminate = true;
                UpdatePrimaryButton.IsVisible = false;
                UpdateNotesButton.IsVisible = false;
                UpdateCancelButton.IsVisible = false;
                DismissUpdate.IsVisible = false;
                break;

            case UpdateBannerState.RevealedInFinder:
                UpdateMessage.Text = string.IsNullOrWhiteSpace(updateStatusMessage)
                    ? Localization.Loc.Instance.Format("updater.macRevealedInFinder", ("version", version))
                    : updateStatusMessage;
                UpdateSubtext.IsVisible = false;
                UpdateProgress.IsVisible = false;
                UpdatePrimaryButton.IsVisible = false;
                UpdateNotesButton.Content = Localization.Loc.Instance["updater.releaseNotes"];
                UpdateNotesButton.IsVisible = true;
                UpdateNotesButton.IsEnabled = true;
                UpdateCancelButton.IsVisible = false;
                DismissUpdate.IsVisible = true;
                DismissUpdate.IsEnabled = true;
                break;

            case UpdateBannerState.Error:
                UpdateMessage.Text = string.IsNullOrWhiteSpace(updateStatusMessage)
                    ? Localization.Loc.Instance["updater.failedAuto"]
                    : updateStatusMessage;
                UpdateSubtext.IsVisible = false;
                UpdateProgress.IsVisible = false;
                UpdatePrimaryButton.Content = Localization.Loc.Instance["app.retry"];
                UpdatePrimaryButton.IsVisible = canAuto;
                UpdatePrimaryButton.IsEnabled = canAuto;
                UpdateNotesButton.Content = Localization.Loc.Instance["updater.openRelease"];
                UpdateNotesButton.IsVisible = true;
                UpdateNotesButton.IsEnabled = true;
                UpdateCancelButton.IsVisible = false;
                DismissUpdate.IsVisible = true;
                DismissUpdate.IsEnabled = true;
                break;
        }

        var shouldShow = IsUpdateBusy ||
            updateState != UpdateBannerState.Available ||
            manualUpdateCheck ||
            (prefs.CheckForUpdatesOnStartup && prefs.DismissedUpdateVersion != startupUpdate.Version);
        UpdateBanner.IsVisible = WindowState != WindowState.FullScreen && !minimal && !miniPlayer && shouldShow;
    }
}
