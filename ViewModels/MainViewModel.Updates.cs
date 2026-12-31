using RyzenTuner.Services;

namespace RyzenTuner.ViewModels;

/// <summary>
/// v5.1.6 Automatic GitHub Releases Updater bindings &amp; commands.
/// </summary>
public sealed partial class MainViewModel
{
    private readonly AutoUpdateService _autoUpdateService = new();
    private UpdateCheckResult? _latestUpdateResult;
    private bool _isCheckingUpdates;
    private bool _isDownloadingUpdate;
    private bool _updateBannerDismissed;
    private double _updateDownloadProgress;
    private string _updateStatusText = $"Versione installata: v{AutoUpdateService.GetCurrentAppVersion()} — controllo automatico attivo all'avvio.";

    public event EventHandler? RestartForUpdateRequested;

    public string CurrentVersionDisplay => $"v{AutoUpdateService.GetCurrentAppVersion()}";

    public bool AutoCheckUpdatesOnStartup
    {
        get => _appSettings.AutoCheckUpdatesOnStartup;
        set
        {
            if (_appSettings.AutoCheckUpdatesOnStartup != value)
            {
                _appSettings.AutoCheckUpdatesOnStartup = value;
                _settingsService.Save(_appSettings);
                OnPropertyChanged();
            }
        }
    }

    public bool IsCheckingUpdates
    {
        get => _isCheckingUpdates;
        private set { _isCheckingUpdates = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanCheckUpdates)); }
    }

    public bool IsDownloadingUpdate
    {
        get => _isDownloadingUpdate;
        private set { _isDownloadingUpdate = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanCheckUpdates)); OnPropertyChanged(nameof(CanInstallUpdate)); }
    }

    public bool CanCheckUpdates => !IsCheckingUpdates && !IsDownloadingUpdate;
    public bool IsUpdateAvailable => _latestUpdateResult?.IsUpdateAvailable == true;
    public bool ShowUpdateBanner => IsUpdateAvailable && !_updateBannerDismissed;
    public bool CanInstallUpdate => IsUpdateAvailable && !IsDownloadingUpdate;
    public double UpdateDownloadProgress { get => _updateDownloadProgress; private set { _updateDownloadProgress = value; OnPropertyChanged(); } }
    public string UpdateStatusText { get => _updateStatusText; private set { _updateStatusText = value; OnPropertyChanged(); } }
    public string UpdateBannerText => _latestUpdateResult?.IsUpdateAvailable == true
        ? $"🚀 Aggiornamento disponibile: RyzenTuner v{_latestUpdateResult.LatestVersion} (attuale {CurrentVersionDisplay})"
        : string.Empty;
    public string LatestReleasePageUrl => _latestUpdateResult?.ReleasePageUrl ?? "https://github.com/Hypekagest/RyzenTuner/releases";

    public void DismissUpdateBanner()
    {
        _updateBannerDismissed = true;
        OnPropertyChanged(nameof(ShowUpdateBanner));
    }

    public async Task CheckForUpdatesAsync(bool silentIfUpToDate = false)
    {
        if (IsCheckingUpdates || IsDownloadingUpdate) return;
        IsCheckingUpdates = true;
        if (!silentIfUpToDate) UpdateStatusText = "Controllo ultima release su GitHub (Hypekagest/RyzenTuner)...";

        try
        {
            var res = await _autoUpdateService.CheckForUpdateAsync();
            _latestUpdateResult = res;
            if (res.IsUpdateAvailable)
            {
                _updateBannerDismissed = false;
                UpdateStatusText = res.StatusMessage;
                LastSmuActionBanner = res.StatusMessage;
                AppendLog($"[Auto-Updater] {res.StatusMessage}");
            }
            else if (!silentIfUpToDate || res.Success)
            {
                UpdateStatusText = res.StatusMessage;
                if (!silentIfUpToDate) AppendLog($"[Auto-Updater] {res.StatusMessage}");
            }

            OnPropertyChanged(nameof(IsUpdateAvailable));
            OnPropertyChanged(nameof(ShowUpdateBanner));
            OnPropertyChanged(nameof(CanInstallUpdate));
            OnPropertyChanged(nameof(UpdateBannerText));
            OnPropertyChanged(nameof(LatestReleasePageUrl));
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    public async Task<(bool Restarting, string Message)> InstallAvailableUpdateAsync()
    {
        if (_latestUpdateResult == null || !_latestUpdateResult.IsUpdateAvailable || IsDownloadingUpdate)
            return (false, "Nessun aggiornamento pronto da installare.");

        IsDownloadingUpdate = true;
        UpdateDownloadProgress = 0;

        try
        {
            var progress = new Progress<double>(pct => UpdateDownloadProgress = pct);
            var statusProgress = new Progress<string>(status => UpdateStatusText = status);
            var (ready, msg) = await _autoUpdateService.DownloadAndLaunchSelfUpdateAsync(
                _latestUpdateResult,
                progress,
                status => ((IProgress<string>)statusProgress).Report(status),
                childSmuHostPid: _smuBridge.SmuHostProcessId);

            UpdateStatusText = msg;
            AppendLog($"[Auto-Updater] {msg}");

            if (ready)
            {
                // P0-04: Cancel and drain in-flight hardware operations BEFORE signaling clean exit & restart!
                await _hwCoordinator.BeginShutdownAsync(drainTimeoutMs: 2500);
                MarkWatchdogCleanExit();
                RestartForUpdateRequested?.Invoke(this, EventArgs.Empty);
            }
            return (ready, msg);
        }
        finally
        {
            IsDownloadingUpdate = false;
        }
    }
}
