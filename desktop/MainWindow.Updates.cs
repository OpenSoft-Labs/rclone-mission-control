using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security;
using System.Text.Json;
using System.Windows;

namespace MissionControl.Desktop;

public partial class MainWindow
{
    private readonly CancellationTokenSource _windowLifetime = new();
    private UpdateChecker.UpdateOffer? _updateOffer;
    private string? _installer;
    private static readonly string UpdateDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RcloneMissionControl", "Updates");

    private static UpdateChecker.ReleaseChannel ReadChannel(RegistryKey? preferences)
    {
        if (Enum.TryParse<UpdateChecker.ReleaseChannel>(preferences?.GetValue("ReleaseChannel") as string, out var channel)
            && Enum.IsDefined(channel)) return channel;
        return preferences?.GetValue("IncludePrereleases") as int? == 1
            ? UpdateChecker.ReleaseChannel.Alpha : UpdateChecker.ReleaseChannel.Stable;
    }

    private void UpdatePreference_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        ShowOffer(null);
        SavePreference(key =>
        {
            key.SetValue("ReleaseChannel", ((UpdateChecker.ReleaseChannel)ChannelSelector.SelectedIndex).ToString());
            key.SetValue("StartupChecks", StartupChecks.IsChecked == true ? 1 : 0);
        }, "Update preferences saved.");
    }

    private bool SavePreference(Action<RegistryKey> write, string message)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(PreferencesKey);
            write(key);
            UpdateStatus.Text = message;
            return true;
        }
        catch (Exception e) when (e is IOException or SecurityException or UnauthorizedAccessException)
        {
            UpdateStatus.Text = "Windows could not save your update preference.";
            return false;
        }
    }

    private void ShowAtSignIn_Click(object sender, RoutedEventArgs e)
    {
        var show = ShowAtSignIn.IsChecked == true;
        if (!SavePreference(key => key.SetValue("ShowWindowAtSignIn", show ? 1 : 0), UpdateStatus.Text))
        {
            ShowAtSignIn.IsChecked = !show;
            MessageBox.Show(this, "Windows could not save your sign-in preference.");
        }
    }

    private void ShowOffer(UpdateChecker.UpdateOffer? offer)
    {
        _updateOffer = offer;
        _installer = null;
        var visible = offer is null ? Visibility.Collapsed : Visibility.Visible;
        DownloadUpdateButton.Visibility = LaterButton.Visibility = SkipButton.Visibility = visible;
        UpdateNotice.Visibility = visible;
        DownloadUpdateButton.Content = "Download, verify & install";
        LaterButton.Content = "Remind tomorrow";
        TransferBar.Visibility = Visibility.Collapsed;
        TransferDetail.Text = "";
        ReleaseNotes.Text = offer?.Notes ?? "";
    }

    private void SetUpdateBusy(bool busy)
    {
        RollbackStable.IsEnabled = RollbackBeta.IsEnabled =
        CheckUpdatesButton.IsEnabled = ChannelSelector.IsEnabled = StartupChecks.IsEnabled =
            DownloadUpdateButton.IsEnabled = SkipButton.IsEnabled = LaterButton.IsEnabled = !busy;
    }

    private void UpdateNotice_Click(object sender, RoutedEventArgs e) => AboutNavigation.IsChecked = true;
    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await CheckUpdatesAsync(false);

    private async void Rollback_Click(object sender, RoutedEventArgs e) =>
        await CheckUpdatesAsync(false, sender == RollbackStable ? UpdateChecker.ReleaseChannel.Stable : UpdateChecker.ReleaseChannel.Beta);

    private async Task CheckUpdatesAsync(bool automatic, UpdateChecker.ReleaseChannel? rollback = null)
    {
        if (!CheckUpdatesButton.IsEnabled) return;
        SetUpdateBusy(true);
        ShowOffer(null);
        UpdateStatus.Text = "Checking GitHub for Windows installers…";
        try
        {
            var channel = rollback ?? (UpdateChecker.ReleaseChannel)ChannelSelector.SelectedIndex;
            var offer = await UpdateChecker.CheckAsync(channel, rollback.HasValue);
            if (!IsLoaded) return;
            if (rollback.HasValue)
            {
                if (offer is null)
                {
                    UpdateStatus.Text = $"No older {channel} installer with a SHA-256 digest was found.";
                    return;
                }
                ShowOffer(offer);
                SkipButton.Visibility = LaterButton.Visibility = UpdateNotice.Visibility = Visibility.Collapsed;
                DownloadUpdateButton.Content = $"Download and verify {offer.Tag}";
                UpdateStatus.Text = $"Rollback from {UpdateChecker.InstalledVersion} to {offer.Tag}. Older setup may install alongside Rclone. Back up your settings and drive mappings first.";
                return;
            }
            if (offer is null || UpdateChecker.CompareVersions(offer.Tag, UpdateChecker.InstalledVersion) <= 0)
            {
                UpdateStatus.Text = offer is null ? $"No eligible {channel} installer was found."
                    : $"Latest eligible version is {offer.Tag}. Your installation is current or newer.";
                return;
            }
            using var key = Registry.CurrentUser.OpenSubKey(PreferencesKey);
            if (automatic && (Equals(key?.GetValue("SkippedVersion"), offer.Tag) ||
                (Equals(key?.GetValue("DeferredVersion"), offer.Tag) &&
                 key?.GetValue("RemindAfter") is long until && DateTime.UtcNow.Ticks < until)))
            {
                UpdateStatus.Text = $"Notifications for {offer.Tag} were deferred. Check manually to review it.";
                return;
            }
            ShowOffer(offer);
            UpdateStatus.Text = $"Latest eligible version is {offer.Tag}.";
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or
            FormatException or SecurityException or IOException or UnauthorizedAccessException)
        {
            UpdateStatus.Text = "The update check failed. Check your connection and try again.";
        }
        finally { SetUpdateBusy(false); }
    }

    private void Later_Click(object sender, RoutedEventArgs e)
    {
        if (_updateOffer is not { } offer) return;
        if (SavePreference(key =>
        {
            key.SetValue("DeferredVersion", offer.Tag);
            key.SetValue("RemindAfter", DateTime.UtcNow.AddDays(1).Ticks, RegistryValueKind.QWord);
        }, $"Deferred {offer.Tag} until tomorrow. Check manually to resume.")) ShowOffer(null);
    }

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        if (_updateOffer is { } offer && SavePreference(key => key.SetValue("SkippedVersion", offer.Tag),
            $"Startup checks will skip {offer.Tag}. A manual check can still install it.")) ShowOffer(null);
    }

    private async void DownloadUpdate_Click(object sender, RoutedEventArgs args)
    {
        if (_updateOffer is not { } offer || !DownloadUpdateButton.IsEnabled) return;
        SetUpdateBusy(true);
        try
        {
            if (_installer is null)
            {
                TransferBar.Value = 0;
                TransferBar.Visibility = Visibility.Visible;
                UpdateStatus.Text = "Downloading and verifying the installer…";
                var progress = new Progress<UpdateDownload.Transfer>(p =>
                {
                    TransferBar.Value = p.Percent;
                    TransferDetail.Text = $"{p.Percent:F0}%   {p.BytesPerSecond / 1048576:F1} MiB/s   {p.Remaining.TotalSeconds:F0} seconds remaining";
                });
                _installer = await UpdateDownload.FetchAsync(offer, UpdateDirectory, progress, _windowLifetime.Token);
                TransferBar.Visibility = Visibility.Collapsed;
                TransferDetail.Text = "Official GitHub asset size and SHA-256 verified.";
            }

            using var verified = await UpdateDownload.OpenVerifiedAsync(_installer, offer, _windowLifetime.Token);
            var rollback = UpdateChecker.CompareVersions(offer.Tag, UpdateChecker.InstalledVersion) < 0;
            var confirmation = MessageBox.Show(
                rollback
                    ? $"Close Mission Control {UpdateChecker.InstalledVersion} and open verified setup for {offer.Tag}?\n\nOlder versions may install alongside rclone.exe, leave this version installed and use separate settings. Review the destination and drive mappings in setup."
                    :
                $"Version {offer.Tag} is downloaded and verified.\n\nMission Control will close and Windows Setup will open. Your Rclone configuration and Mission Control preferences will be preserved.\n\nInstall this update now?",
                rollback ? "Confirm rollback" : "Install verified Mission Control update",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information,
                rollback ? MessageBoxResult.No : MessageBoxResult.Yes);
            if (confirmation != MessageBoxResult.Yes)
            {
                UpdateStatus.Text = $"Verified installer for {offer.Tag} is ready. Select install when you are ready to close Mission Control.";
                DownloadUpdateButton.Content = rollback ? $"Open setup for {offer.Tag}" : "Install verified update";
                LaterButton.Content = "Install later";
                return;
            }

            UpdateStatus.Text = "Opening verified Windows Setup…";
            var start = new ProcessStartInfo(_installer) { UseShellExecute = true };
            if (!rollback)
            {
                start.ArgumentList.Add("--upgrade-from");
                start.ArgumentList.Add(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
            }
            using var setup = Process.Start(start) ?? throw new IOException("Windows could not start setup.");
            Close();
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or InvalidDataException or
            IOException or UnauthorizedAccessException or Win32Exception)
        {
            ShowOffer(offer);
            UpdateStatus.Text = "Update stopped. " + RedactError(e.Message);
        }
        finally { SetUpdateBusy(false); }
    }
}
