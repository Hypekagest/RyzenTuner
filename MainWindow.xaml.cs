using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using Microsoft.Win32;
using RyzenTuner.Models;
using RyzenTuner.ViewModels;
using RyzenTuner.Views;

namespace RyzenTuner;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly Services.SystemTrayService _trayService = new();
    private readonly Services.GlobalHotkeyService _hotkeyService = new();
    private bool _allowTrueExit;
    private int _draggedFanPointIndex = -1;
    private double _savedAdvancedWidth = 1340;
    private double _savedAdvancedHeight = 880;
    private HwndSource? _hwndSource;
    private DateTime _lastSurfaceRefreshUtc = DateTime.MinValue;

    private const int WmActivateApp = 0x001C;
    private const int WmDisplayChange = 0x007E;
    private const int WmPowerBroadcast = 0x0218;
    private const int WmExitSizeMove = 0x0232;
    private const int WmDwmCompositionChanged = 0x031E;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint RdwInvalidate = 0x0001;
    private const uint RdwErase = 0x0004;
    private const uint RdwAllChildren = 0x0080;
    private const uint RdwUpdateNow = 0x0100;
    private const uint RdwFrame = 0x0400;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            ApplyDarkWindowFrame();
            AttachDwmRecoveryHooks();
            InitializeTrayAndHotkeys();
        };
        StateChanged += (_, _) => UpdateWindowChromeState();
        UpdateWindowChromeState();

        _vm = new MainViewModel();
        DataContext = _vm;

        _vm.VfCurveUpdated += (_, pts) => Dispatcher.BeginInvoke(() => RenderVfCurve(pts));
        _vm.RadeonFanCurveChanged += (_, _) => Dispatcher.BeginInvoke(RenderRadeonFanCurve);
        _vm.GlobalHotkeysChanged += (_, enabled) => Dispatcher.BeginInvoke(() => _hotkeyService.Attach(this, enabled));
        _vm.UiModeChanged += (_, isEasy) => Dispatcher.BeginInvoke(() => ApplyWindowSizeForUiMode(isEasy));
        _vm.RestartForUpdateRequested += (_, _) => Dispatcher.BeginInvoke(() => { _allowTrueExit = true; Application.Current.Shutdown(); });
        ApplyWindowSizeForUiMode(_vm.IsEasyMode);

        Loaded += async (_, _) =>
        {
            _vm.IsUiDispatcherRunning = true;
            if (_vm.Loc.IsEnglish)
            {
                _vm.Loc.ApplyToVisualTree(this);
            }
            if (App.IsStartupLaunch)
            {
                if (_vm.StartMinimizedOnStartup)
                {
                    WindowState = WindowState.Minimized;
                }
                await _vm.ExecuteStartupAutoApplyAsync();
            }

            if (_vm.CloudFleetOptIn && Services.CloudFleetService.ResolvePriorsUrl(_vm.CloudCollectorUrl) != null)
            {
                _ = _vm.SyncCloudFleetAsync();
            }

            if (_vm.AutoCheckUpdatesOnStartup && !App.IsStartupLaunch)
            {
                _ = _vm.CheckForUpdatesAsync(silentIfUpToDate: true);
            }

            if (!App.IsStartupLaunch)
            {
                var crashCp = _vm.PendingCrashCheckpoint;
                if (crashCp != null)
                {
                    // P0-05: Validate checkpoint BEFORE mutating ML, cores or profiles, and route exhaustively by TunerKind!
                    var plan = _vm.PlanCrashCheckpointRecovery(crashCp, userConfirmedResume: true);
                    if (!plan.IsValid)
                    {
                        _vm.DiscardCrashCheckpoint();
                    }
                    else
                    {
                        string crashDetail = crashCp.Phase == "Stage1Core"
                            ? $"Core #{crashCp.AttemptedCoreIndex} (CO {crashCp.AttemptedCoreCo})"
                            : $"{crashCp.AttemptedFreqMHz} MHz";

                        string actionPrompt = plan.Route == MainViewModel.CrashRecoveryRoute.RestartSingleCoreFresh
                            ? $"Vuoi avviare un nuovo test Single-Core (1T-4T) pulito (senza toccare i profili All-Core)?\n• SÌ = Nuovo test Single-Core OC\n• NO = Scarta checkpoint e mantieni i profili attuali"
                            : $"Vuoi RIPRENDERE la doppia verifica 2/2 da {plan.ResumeFreqMHz} MHz?\n• SÌ = Riprendi {plan.TunerLabel} da {plan.ResumeFreqMHz} MHz\n• NO = Mantieni l'ultimo step verificato ({plan.SafeFreqMHz} MHz)";

                        var choice = MessageBox.Show(
                            $"Rilevato riavvio imprevisto durante {plan.TunerLabel} ({crashDetail}).\n\n{actionPrompt}",
                            "RyzenTuner — Crash Recovery Automatico",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Warning);

                        var chosenPlan = _vm.PlanCrashCheckpointRecovery(crashCp, userConfirmedResume: choice == MessageBoxResult.Yes);
                        switch (chosenPlan.Route)
                        {
                            case MainViewModel.CrashRecoveryRoute.ResumeGamingOc:
                                _vm.RecoverStableStateFromCrashCheckpoint(crashCp, recordCrashObservation: false);
                                _vm.ActiveNavIndex = 2;
                                await _vm.StartPerCoreGamingOcAsync(crashCp);
                                break;

                            case MainViewModel.CrashRecoveryRoute.ResumeAllCoreOc:
                                _vm.RecoverStableStateFromCrashCheckpoint(crashCp, recordCrashObservation: false);
                                _vm.ActiveNavIndex = 2;
                                await _vm.StartAllCoreAutoTuneAsync(crashCp);
                                break;

                            case MainViewModel.CrashRecoveryRoute.RestartSingleCoreFresh:
                                // P0-05: SingleCoreTableOc NEVER enters StartAllCoreAutoTuneAsync!
                                _vm.DiscardCrashCheckpoint();
                                _vm.RecoverStableStateFromCrashCheckpoint(crashCp, recordCrashObservation: false);
                                _vm.ActiveNavIndex = 1;
                                await _vm.StartSingleCoreTierOcAsync();
                                break;

                            case MainViewModel.CrashRecoveryRoute.KeepSafeRecovered:
                                _vm.RecoverStableStateFromCrashCheckpoint(crashCp, recordCrashObservation: false);
                                _vm.DiscardCrashCheckpoint();
                                break;

                            default:
                                _vm.DiscardCrashCheckpoint();
                                break;
                        }
                    }
                }
            }
        };

        if (Application.Current != null)
        {
            Application.Current.SessionEnding += (_, _) => _allowTrueExit = true;
        }

        Closing += (_, args) =>
        {
            if (!_allowTrueExit && _vm.MinimizeToTray && _trayService.IsAttached)
            {
                args.Cancel = true;
                Hide();
                _vm.SetWindowHiddenInTray(true);
            }
        };

        IsVisibleChanged += (_, _) =>
        {
            _vm?.SetWindowHiddenInTray(!IsVisible || WindowState == WindowState.Minimized);
        };

        StateChanged += (_, _) =>
        {
            _vm?.SetWindowHiddenInTray(!IsVisible || WindowState == WindowState.Minimized);
        };

        Closed += (_, _) =>
        {
            DetachDwmRecoveryHooks();
            try { _hotkeyService.Dispose(); } catch { }
            try { _trayService.Dispose(); } catch { }
            _vm.Dispose();
        };
    }

    private void InitializeTrayAndHotkeys()
    {
        _trayService.RestoreRequested += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            _vm.SetWindowHiddenInTray(false);
        });
        _trayService.SwitchPbo2Requested += (_, _) => Dispatcher.BeginInvoke(() => { _vm.ActiveMode = OperatingMode.Pbo2CurveOptimizer; _vm.ApplyActiveModeToSmu(); });
        _trayService.SwitchHybridRequested += (_, _) => Dispatcher.BeginInvoke(() => { _vm.HybridOcEnabled = true; });
        _trayService.RevertStockRequested += (_, _) => Dispatcher.BeginInvoke(() => { _vm.RevertToSafeStock(); });
        _trayService.ExitRequested += (_, _) => Dispatcher.BeginInvoke(() => { _allowTrueExit = true; Close(); });
        _trayService.Attach(this);

        _hotkeyService.EmergencyStockPressed += (_, _) => Dispatcher.BeginInvoke(() => _vm.RevertToSafeStock());
        _hotkeyService.Attach(this, _vm.GlobalHotkeysEnabled);
    }

    private void ApplyDarkWindowFrame()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        try
        {
            int useDark = 1;
            _ = DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int));
            _ = DwmSetWindowAttribute(hwnd, 19, ref useDark, sizeof(int));
        }
        catch { }

        try
        {
            int round = 2; // DWMWCP_ROUND
            _ = DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
        }
        catch { }

        try
        {
            int borderColor = 0x0040332E; // BGR for #2E3340
            _ = DwmSetWindowAttribute(hwnd, 34, ref borderColor, sizeof(int));
        }
        catch { }

        try
        {
            int captionColor = 0x00191412; // BGR for #121419
            _ = DwmSetWindowAttribute(hwnd, 35, ref captionColor, sizeof(int));
        }
        catch { }
    }

    private void AttachDwmRecoveryHooks()
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                _hwndSource = HwndSource.FromHwnd(hwnd);
                _hwndSource?.AddHook(WindowRecoveryWndProc);
            }
            SystemEvents.DisplaySettingsChanged += OnDisplayOrSessionChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;
        }
        catch { }
    }

    private void DetachDwmRecoveryHooks()
    {
        try
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplayOrSessionChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            _hwndSource?.RemoveHook(WindowRecoveryWndProc);
            _hwndSource = null;
        }
        catch { }
    }

    private void OnDisplayOrSessionChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(ForceDwmSurfaceRefresh, System.Windows.Threading.DispatcherPriority.Render);
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionUnlock || e.Reason == SessionSwitchReason.ConsoleConnect)
        {
            Dispatcher.BeginInvoke(ForceDwmSurfaceRefresh, System.Windows.Threading.DispatcherPriority.Render);
        }
    }

    private IntPtr WindowRecoveryWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmDisplayChange ||
            msg == WmDwmCompositionChanged ||
            msg == WmPowerBroadcast ||
            msg == WmExitSizeMove ||
            (msg == WmActivateApp && wParam != IntPtr.Zero))
        {
            Dispatcher.BeginInvoke(ForceDwmSurfaceRefresh, System.Windows.Threading.DispatcherPriority.Render);
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// Forces Windows 11 DWM &amp; WPF HwndTarget to resynchronize the non-client/client surface
    /// after multi-monitor DPI/mode switches, fullscreen 3D alt-tabs, or DWM resets (prevents solid-gray stuck window!).
    /// </summary>
    private void ForceDwmSurfaceRefresh()
    {
        try
        {
            if (!IsVisible || WindowState == WindowState.Minimized) return;
            var now = DateTime.UtcNow;
            if ((now - _lastSurfaceRefreshUtc).TotalMilliseconds < 350) return;
            _lastSurfaceRefreshUtc = now;

            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
                RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero, RdwInvalidate | RdwErase | RdwFrame | RdwAllChildren | RdwUpdateNow);
            }
            InvalidateVisual();
            RootWindowBorder?.InvalidateVisual();
        }
        catch { }
    }

    private void UpdateWindowChromeState()
    {
        if (RootWindowBorder == null || MaximizeIcon == null || MaximizeButton == null) return;

        if (WindowState == WindowState.Maximized)
        {
            RootWindowBorder.Padding = new Thickness(7);
            RootWindowBorder.BorderThickness = new Thickness(0);
            MaximizeIcon.Data = Geometry.Parse("M 2.5,0.5 H 9.5 V 7.5 M 0.5,2.5 H 7.5 V 9.5 H 0.5 Z");
            MaximizeButton.ToolTip = "Ripristina";
        }
        else
        {
            RootWindowBorder.Padding = new Thickness(0);
            RootWindowBorder.BorderThickness = new Thickness(1);
            MaximizeIcon.Data = Geometry.Parse("M 0.5,0.5 H 9.5 V 9.5 H 0.5 Z");
            MaximizeButton.ToolTip = "Ingrandisci";
        }
    }

    private void WindowMinimize_Click(object sender, RoutedEventArgs e)
    {
        SystemCommands.MinimizeWindow(this);
    }

    private void WindowMaximizeRestore_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            SystemCommands.RestoreWindow(this);
        }
        else
        {
            SystemCommands.MaximizeWindow(this);
        }
    }

    private void WindowClose_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.MinimizeToTray && _trayService.IsAttached && !_allowTrueExit)
        {
            Hide();
            return;
        }
        SystemCommands.CloseWindow(this);
    }

    private void NavItem_Checked(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        if (sender is RadioButton rb && rb.Tag is string tag && int.TryParse(tag, out int idx))
        {
            _vm.ActiveNavIndex = idx;
        }
    }

    private void GoToAutoTuner_Click(object sender, RoutedEventArgs e)
    {
        _vm.ActiveNavIndex = 1;
    }

    private void ActivateAutoTunerProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is AutoTunerProfileCardItem item)
        {
            var res = _vm.ActivateAutoTunerProfile(item.Profile);
            if (!res.Success)
            {
                MessageBox.Show(res.Message, $"RyzenTuner — {item.Name}", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
    }

    private void ActivateProfileRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is ProfileTableRow row)
        {
            var res = _vm.ActivateProfileTableRow(row);
            if (!res.Success)
            {
                MessageBox.Show(res.Message, $"RyzenTuner — {row.Name}", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void ActivateSelectedProfileRow_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedProfileRow != null)
        {
            var res = _vm.ActivateProfileTableRow(_vm.SelectedProfileRow);
            if (!res.Success)
            {
                MessageBox.Show(res.Message, $"RyzenTuner — {_vm.SelectedProfileRow.Name}", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void ResetTelemetryPeaks_Click(object sender, RoutedEventArgs e)
    {
        _vm.ResetProTelemetryPeaks();
    }

    private void SaveProfilesTable_Click(object sender, RoutedEventArgs e)
    {
        _vm.SaveCurrentCoreCoIntoSelectedRow();
    }

    private void ResetProfilesTable_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            $"Ripristinare tutte le righe della Profiles Table ai valori sicuri calibrati per {_vm.Safety.Codename}?\n\n(Utile per eliminare vecchie frequenze non valide come 4950 MHz ereditate da versioni precedenti.)",
            "RyzenTuner — Reset Profiles Table",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm == MessageBoxResult.Yes)
        {
            _vm.ResetProfilesTableToDefaults();
        }
    }

    private void DeleteProfileRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is ProfileTableRow row)
        {
            ConfirmAndDeleteProfileRow(row);
        }
    }

    private void DeleteSelectedProfileRow_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedProfileRow != null)
        {
            ConfirmAndDeleteProfileRow(_vm.SelectedProfileRow);
        }
    }

    private void ConfirmAndDeleteProfileRow(ProfileTableRow row)
    {
        if (_vm.ProfilesTable.Count <= 1)
        {
            MessageBox.Show(
                "Deve rimanere almeno una riga nella Profiles Table.\nUsa '↺ Reset' per ripristinare i profili di default.",
                "RyzenTuner — Profiles Table",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var confirm = MessageBox.Show(
            $"Eliminare il profilo '{row.Name}' dalla Profiles Table?\n\n(Se esiste un file profilo con lo stesso nome verrà rimosso definitivamente così non ricomparirà al riavvio.)",
            "RyzenTuner — Elimina Profilo",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm == MessageBoxResult.Yes)
        {
            _vm.DeleteProfileTableRow(row);
        }
    }

    private void DeleteAutoTunerProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is AutoTunerProfileCardItem item)
        {
            var confirm = MessageBox.Show(
                $"Eliminare il profilo '{item.Name}'?",
                "RyzenTuner",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm == MessageBoxResult.Yes)
            {
                _vm.DeleteAutoTunerProfile(item.Profile);
            }
        }
    }

    private void ApplyLiveSmu_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.ActiveMode == OperatingMode.ManualAllCoreOc &&
            _vm.ActiveManualVoltageV > _vm.Safety.RecommendedMaxDailyVoltageV)
        {
            var confirm = MessageBox.Show(
                $"La tensione impostata ({_vm.ActiveManualVoltageV:F3}V) supera il livello daily consigliato ({_vm.Safety.RecommendedMaxDailyVoltageV:F3}V), pur restando entro il limite massimo sicuro ({_vm.Safety.HardMaxVoltageV:F3}V).\n\nVuoi procedere?",
                "RyzenTuner — Conferma Sicurezza Tensione",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
        }

        var prevSnapshot = _vm.CaptureCurrentCpuSnapshot();
        bool needsDeadMan = _vm.ShouldTriggerCpuDeadManSwitch();
        string diffSummary = _vm.PendingCpuDiffText;

        var res = _vm.ApplyActiveModeToSmu(explicitUserResumeAutomations: true);
        if (res.Success && !res.SimulatedOnly && needsDeadMan)
        {
            var dlg = new StabilityConfirmDialog("Conferma Stabilità CPU (Manual OC)", diffSummary, timeoutSeconds: 15)
            {
                Owner = this
            };
            bool confirmed = dlg.ShowDialog() == true && dlg.UserConfirmed;
            if (!confirmed)
            {
                var rollback = _vm.RollbackCpuToSnapshot(prevSnapshot, "Dead-Man Switch 15s (non confermato)");
                MessageBox.Show(rollback.Message, "RyzenTuner — Ripristino Automatico", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        MessageBox.Show(res.Message, "RyzenTuner", MessageBoxButton.OK,
            res.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void ApplyManualOcSafe_Click(object sender, RoutedEventArgs e)
    {
        _vm.ActiveMode = OperatingMode.ManualAllCoreOc;
        ApplyLiveSmu_Click(sender, e);
    }

    private void RevertStock_Click(object sender, RoutedEventArgs e)
    {
        var res = _vm.RevertToSafeStock();
        MessageBox.Show(res.Message, "RyzenTuner", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void CoreCoMinus_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is CoreTelemetry core)
        {
            _vm.NudgeCoreCo(core, -1);
        }
    }

    private void CoreCoPlus_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is CoreTelemetry core)
        {
            _vm.NudgeCoreCo(core, +1);
        }
    }

    private void DiagPresetFast_Click(object sender, RoutedEventArgs e) => _vm.ApplyDiagnosticPreset(15, 3, 10);
    private void DiagPresetStd_Click(object sender, RoutedEventArgs e) => _vm.ApplyDiagnosticPreset(30, 4, 5);
    private void DiagPresetDeep_Click(object sender, RoutedEventArgs e) => _vm.ApplyDiagnosticPreset(60, 6, 5);

    private async void StartAllCores_Click(object sender, RoutedEventArgs e)
    {
        await _vm.StartDiagnosticAsync(singleCoreOnly: false);
    }

    private void StopDiagnostic_Click(object sender, RoutedEventArgs e) => _vm.StopDiagnostic();

    private async void StartAllCoreAutoTune_Click(object sender, RoutedEventArgs e)
    {
        await _vm.StartAllCoreAutoTuneAsync();
    }

    private void StopAllCoreAutoTune_Click(object sender, RoutedEventArgs e) => _vm.StopAllCoreAutoTune();

    private async void StartPerCoreGamingOc_Click(object sender, RoutedEventArgs e)
    {
        await _vm.StartPerCoreGamingOcAsync();
    }

    private void StopPerCoreGamingOc_Click(object sender, RoutedEventArgs e) => _vm.StopPerCoreGamingOc();

    private async void StartSingleCoreTierOc_Click(object sender, RoutedEventArgs e)
    {
        await _vm.StartSingleCoreTierOcAsync();
    }

    private void StopSingleCoreTierOc_Click(object sender, RoutedEventArgs e) => _vm.StopSingleCoreTierOc();

    private void ApplyRecommendedCo_Click(object sender, RoutedEventArgs e) => _vm.ApplyRecommendedCoToProfile();

    private void BrowseExternalTool_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Seleziona eseguibile Stress Test (es. y-cruncher.exe / prime95.exe)",
            Filter = "Eseguibili (*.exe)|*.exe|Tutti i file (*.*)|*.*"
        };

        if (dialog.ShowDialog() == true)
        {
            _vm.ExternalToolPath = dialog.FileName;
            _vm.UseExternalStressTool = true;
        }
    }

    private void PresetYCruncher_Click(object sender, RoutedEventArgs e)
    {
        _vm.ExternalToolArgs = "skip-warnings stress BBP VT3 -TL:{seconds}";
    }

    private void ExportReport_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Esporta Report Diagnostico Completo",
            Filter = "Markdown (*.md)|*.md|Testo (*.txt)|*.txt",
            FileName = $"RyzenTuner_Report_{DateTime.Now:yyyyMMdd_HHmm}.md"
        };

        if (dialog.ShowDialog() == true)
        {
            File.WriteAllText(dialog.FileName, _vm.BuildFullReport());
            MessageBox.Show($"Report salvato in:\n{dialog.FileName}", "RyzenTuner", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void SaveProfile_Click(object sender, RoutedEventArgs e)
    {
        _vm.SaveCurrentProfile();
        MessageBox.Show("Profilo salvato correttamente.", "RyzenTuner", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void NewProfile_Click(object sender, RoutedEventArgs e) => _vm.CreateNewProfile();
    private void DeleteProfile_Click(object sender, RoutedEventArgs e) => _vm.DeleteSelectedProfile();
    private void ApplyBulkCo_Click(object sender, RoutedEventArgs e) => _vm.ApplyBulkCoOffset();

    private void ExportProfileJson_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedProfile == null) return;
        var dialog = new SaveFileDialog
        {
            Title = "Esporta Profilo RyzenTuner",
            Filter = "Profilo RyzenTuner (*.json)|*.json",
            FileName = $"{_vm.SelectedProfile.Name.Replace(' ', '_')}.json"
        };

        if (dialog.ShowDialog() == true)
        {
            _vm.ExportSelectedProfileToFile(dialog.FileName);
            MessageBox.Show($"Profilo esportato in:\n{dialog.FileName}", "RyzenTuner", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void ImportProfileJson_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Importa Profilo RyzenTuner",
            Filter = "Profilo RyzenTuner (*.json)|*.json|Tutti i file (*.*)|*.*"
        };

        if (dialog.ShowDialog() == true)
        {
            try
            {
                var imported = _vm.ImportProfileFromFile(dialog.FileName);
                MessageBox.Show($"Profilo '{imported.Name}' caricato e validato nei limiti sicuri della CPU.", "RyzenTuner", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Impossibile importare il profilo:\n{ex.Message}", "RyzenTuner — Errore", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void ApplyPowerPlan_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.ApplySelectedPowerPlan())
        {
            MessageBox.Show("Impossibile cambiare il piano energetico selezionato.", "RyzenTuner", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ReloadSmu_Click(object sender, RoutedEventArgs e) => _vm.ReinitializeSmuBridge();

    private void ToggleStartupTask_Click(object sender, RoutedEventArgs e)
    {
        bool enable = !_vm.IsStartupTaskRegistered;
        var (ok, msg) = _vm.ToggleWindowsStartup(enable);
        MessageBox.Show(msg, "RyzenTuner — Avvio Automatico", MessageBoxButton.OK,
            ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private async void InstallPawnIo_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn) btn.IsEnabled = false;
        try
        {
            var res = await _vm.InstallPawnIoAsync();
            MessageBox.Show(res.Message, "RyzenTuner — PawnIO", MessageBoxButton.OK,
                res.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        finally
        {
            if (sender is Button b) b.IsEnabled = true;
        }
    }

    private async void DownloadZenStates_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn) btn.IsEnabled = false;
        try
        {
            var res = await _vm.DownloadZenStatesCoreAsync();
            MessageBox.Show(res.Message, "RyzenTuner — ZenStates-Core", MessageBoxButton.OK,
                res.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        finally
        {
            if (sender is Button b) b.IsEnabled = true;
        }
    }

    private void OpenPawnIoSite_Click(object sender, RoutedEventArgs e)
    {
        Services.SecurityHelper.OpenHttpsUrlDeElevated("https://pawnio.eu/");
    }

    private void OpenGitHubRepo_Click(object sender, RoutedEventArgs e)
    {
        Services.SecurityHelper.OpenHttpsUrlDeElevated("https://github.com/Hypekagest/RyzenTuner");
    }

    private void ApplyAiPredictions_Click(object sender, RoutedEventArgs e)
    {
        _vm.ApplyAiPredictionsToProfile();
        MessageBox.Show("Predizioni RyzenPilot AI applicate e salvate nel profilo attivo.", "RyzenPilot AI", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void SyncCloudFleet_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn) btn.IsEnabled = false;
        try
        {
            var (_, msg) = await _vm.SyncCloudFleetAsync();
            MessageBox.Show(msg, "RyzenPilot Cloud Fleet", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            if (sender is Button b) b.IsEnabled = true;
        }
    }

    private async void UploadCloudFleet_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn) btn.IsEnabled = false;
        try
        {
            var (_, msg) = await _vm.UploadToCloudFleetAsync();
            MessageBox.Show(msg, "RyzenPilot Cloud Fleet", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            if (sender is Button b) b.IsEnabled = true;
        }
    }

    private void OpenModulesFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_vm.ModulesFolderPath);
            Services.SecurityHelper.OpenLocalPathDeElevated(_vm.ModulesFolderPath);
        }
        catch { }
    }

    private void OpenProfilesFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_vm.ProfilesFolderPath);
            Services.SecurityHelper.OpenLocalPathDeElevated(_vm.ProfilesFolderPath);
        }
        catch { }
    }

    private void LaunchRyzenMaster_Click(object sender, RoutedEventArgs e)
    {
        if (!_vm.TryLaunchRyzenMaster())
        {
            MessageBox.Show("AMD Ryzen Master non trovato nel percorso predefinito.", "RyzenTuner", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void RefreshWhea_Click(object sender, RoutedEventArgs e) => _vm.RefreshWheaEvents();

    private void CopyBiosGuide_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_vm.BiosGuidePreview))
        {
            Clipboard.SetText(_vm.BiosGuidePreview);
            MessageBox.Show("Guida BIOS copiata negli appunti.", "RyzenTuner", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void ExportBiosGuide_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Esporta Guida BIOS RyzenTuner",
            Filter = "File di testo (*.txt)|*.txt",
            FileName = $"RyzenTuner_BIOS_{DateTime.Now:yyyyMMdd_HHmm}.txt"
        };

        if (dialog.ShowDialog() == true)
        {
            File.WriteAllText(dialog.FileName, _vm.BiosGuidePreview);
            MessageBox.Show($"Guida BIOS salvata in:\n{dialog.FileName}", "RyzenTuner", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    // =========================================================================
    // ENTHUSIAST LAB EVENT HANDLERS & V/F CURVE / FAN CURVE RENDERERS
    // =========================================================================

    private const double FanPadL = 38, FanPadR = 18, FanPadT = 18, FanPadB = 24;
    private const double FanMinT = 20, FanMaxT = 100, FanMinS = 0, FanMaxS = 100;

    private (double X, double Y) FanDataToCanvas(double tempC, double speedPct, double w, double h)
    {
        double plotW = Math.Max(20, w - FanPadL - FanPadR);
        double plotH = Math.Max(20, h - FanPadT - FanPadB);
        double x = FanPadL + Math.Clamp((tempC - FanMinT) / (FanMaxT - FanMinT), 0, 1) * plotW;
        double y = FanPadT + plotH - Math.Clamp((speedPct - FanMinS) / (FanMaxS - FanMinS), 0, 1) * plotH;
        return (x, y);
    }

    private (int TempC, int SpeedPct) CanvasToFanData(Point pt, double w, double h)
    {
        double plotW = Math.Max(20, w - FanPadL - FanPadR);
        double plotH = Math.Max(20, h - FanPadT - FanPadB);
        double tNorm = Math.Clamp((pt.X - FanPadL) / plotW, 0, 1);
        double sNorm = Math.Clamp(1.0 - (pt.Y - FanPadT) / plotH, 0, 1);
        int tempC = (int)Math.Round(FanMinT + tNorm * (FanMaxT - FanMinT));
        int speedPct = (int)Math.Round(FanMinS + sNorm * (FanMaxS - FanMinS));
        return (tempC, speedPct);
    }

    private void RadeonFanCurveCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RenderRadeonFanCurve();

    private void RadeonFanCurveCanvas_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (RadeonFanCurveCanvas == null || _vm?.RadeonProfile == null) return;
        double w = RadeonFanCurveCanvas.ActualWidth;
        double h = RadeonFanCurveCanvas.ActualHeight;
        if (w < 60 || h < 40) return;

        Point pos = e.GetPosition(RadeonFanCurveCanvas);
        int[] temps = _vm.RadeonProfile.FanTempsC;
        int[] speeds = _vm.RadeonProfile.FanSpeedsPct;

        int nearest = -1;
        double bestDist = 24.0;
        for (int i = 0; i < 5; i++)
        {
            var (px, py) = FanDataToCanvas(temps[i], speeds[i], w, h);
            double d = Math.Sqrt((pos.X - px) * (pos.X - px) + (pos.Y - py) * (pos.Y - py));
            if (d < bestDist)
            {
                bestDist = d;
                nearest = i;
            }
        }

        if (nearest >= 0)
        {
            _draggedFanPointIndex = nearest;
            RadeonFanCurveCanvas.CaptureMouse();
            var (t, s) = CanvasToFanData(pos, w, h);
            _vm.SetFanCurvePoint(_draggedFanPointIndex, t, s);
            RenderRadeonFanCurve();
        }
    }

    private void RadeonFanCurveCanvas_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_draggedFanPointIndex < 0 || RadeonFanCurveCanvas == null || _vm == null) return;
        if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed)
        {
            _draggedFanPointIndex = -1;
            RadeonFanCurveCanvas.ReleaseMouseCapture();
            RenderRadeonFanCurve();
            return;
        }

        Point pos = e.GetPosition(RadeonFanCurveCanvas);
        var (t, s) = CanvasToFanData(pos, RadeonFanCurveCanvas.ActualWidth, RadeonFanCurveCanvas.ActualHeight);
        _vm.SetFanCurvePoint(_draggedFanPointIndex, t, s);
        RenderRadeonFanCurve();
    }

    private void RadeonFanCurveCanvas_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_draggedFanPointIndex >= 0 && RadeonFanCurveCanvas != null)
        {
            _draggedFanPointIndex = -1;
            RadeonFanCurveCanvas.ReleaseMouseCapture();
            RenderRadeonFanCurve();
        }
    }

    private void RenderRadeonFanCurve()
    {
        if (RadeonFanCurveCanvas == null || _vm?.RadeonProfile == null) return;
        double w = RadeonFanCurveCanvas.ActualWidth;
        double h = RadeonFanCurveCanvas.ActualHeight;
        if (w < 60 || h < 40) return;

        RadeonFanCurveCanvas.Children.Clear();
        double plotW = Math.Max(20, w - FanPadL - FanPadR);
        double plotH = Math.Max(20, h - FanPadT - FanPadB);

        // Horizontal grid lines (25%, 50%, 75%, 100%)
        foreach (int pct in new[] { 25, 50, 75, 100 })
        {
            var (_, y) = FanDataToCanvas(FanMinT, pct, w, h);
            RadeonFanCurveCanvas.Children.Add(new Line
            {
                X1 = FanPadL, X2 = w - FanPadR, Y1 = y, Y2 = y,
                Stroke = new SolidColorBrush(Color.FromRgb(36, 42, 54)),
                StrokeThickness = 1
            });
            var lbl = new TextBlock { Text = $"{pct}%", FontSize = 9.5, Foreground = new SolidColorBrush(Color.FromRgb(123, 132, 148)) };
            Canvas.SetLeft(lbl, 3);
            Canvas.SetTop(lbl, y - 6);
            RadeonFanCurveCanvas.Children.Add(lbl);
        }

        // Vertical temperature ticks (30..90°C)
        foreach (int deg in new[] { 30, 40, 50, 60, 70, 80, 90 })
        {
            var (x, _) = FanDataToCanvas(deg, FanMinS, w, h);
            RadeonFanCurveCanvas.Children.Add(new Line
            {
                X1 = x, X2 = x, Y1 = FanPadT, Y2 = FanPadT + plotH,
                Stroke = new SolidColorBrush(Color.FromRgb(30, 35, 46)),
                StrokeThickness = 1
            });
            var lbl = new TextBlock { Text = $"{deg}°C", FontSize = 9.5, Foreground = new SolidColorBrush(Color.FromRgb(123, 132, 148)) };
            Canvas.SetLeft(lbl, x - 12);
            Canvas.SetTop(lbl, h - 18);
            RadeonFanCurveCanvas.Children.Add(lbl);
        }

        // Live GPU Edge temperature marker
        if (_vm.RadeonTelemetry.IsLiveData && _vm.RadeonTelemetry.EdgeTempC > 20)
        {
            var (tx, _) = FanDataToCanvas(_vm.RadeonTelemetry.EdgeTempC, FanMinS, w, h);
            RadeonFanCurveCanvas.Children.Add(new Line
            {
                X1 = tx, X2 = tx, Y1 = FanPadT, Y2 = FanPadT + plotH,
                Stroke = new SolidColorBrush(Color.FromRgb(86, 194, 214)),
                StrokeThickness = 1.5,
                StrokeDashArray = new DoubleCollection { 3, 2 }
            });
        }

        // Fixed Fan Speed flat horizontal line mode
        if (_vm.RadeonFixedFanEnabled)
        {
            var (x0, yFixed) = FanDataToCanvas(FanMinT, _vm.RadeonFixedFanPercent, w, h);
            var (x1, _) = FanDataToCanvas(FanMaxT, _vm.RadeonFixedFanPercent, w, h);
            var fixedFill = new Rectangle
            {
                Width = Math.Max(4, x1 - x0),
                Height = Math.Max(2, (FanPadT + plotH) - yFixed),
                Fill = new SolidColorBrush(Color.FromArgb(40, 67, 196, 129))
            };
            Canvas.SetLeft(fixedFill, x0);
            Canvas.SetTop(fixedFill, yFixed);
            RadeonFanCurveCanvas.Children.Add(fixedFill);

            RadeonFanCurveCanvas.Children.Add(new Line
            {
                X1 = x0, X2 = x1, Y1 = yFixed, Y2 = yFixed,
                Stroke = new SolidColorBrush(Color.FromRgb(67, 196, 129)),
                StrokeThickness = 2.6
            });

            var fixedBadge = new TextBlock
            {
                Text = $"🔒 VELOCITÀ FISSA: {_vm.RadeonFixedFanPercent}% (trascina un punto qualsiasi per tornare alla curva)",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(67, 196, 129))
            };
            Canvas.SetLeft(fixedBadge, FanPadL + 10);
            Canvas.SetTop(fixedBadge, Math.Max(FanPadT, yFixed - 18));
            RadeonFanCurveCanvas.Children.Add(fixedBadge);
        }

        int[] temps = _vm.RadeonProfile.FanTempsC;
        int[] speeds = _vm.RadeonProfile.FanSpeedsPct;
        if (temps.Length < 5 || speeds.Length < 5) return;

        bool curveActive = !_vm.RadeonFixedFanEnabled && _vm.RadeonCustomFanCurveEnabled;
        var fillPoly = new Polygon
        {
            Fill = new SolidColorBrush(curveActive ? Color.FromArgb(46, 255, 123, 41) : Color.FromArgb(18, 120, 128, 145))
        };
        var curve = new Polyline
        {
            Stroke = new SolidColorBrush(curveActive ? Color.FromRgb(255, 123, 41) : Color.FromRgb(110, 118, 135)),
            StrokeThickness = curveActive ? 2.4 : 1.5,
            StrokeDashArray = curveActive ? null : new DoubleCollection { 4, 3 }
        };

        var (firstX, _) = FanDataToCanvas(temps[0], speeds[0], w, h);
        fillPoly.Points.Add(new Point(firstX, FanPadT + plotH));

        for (int i = 0; i < 5; i++)
        {
            var (x, y) = FanDataToCanvas(temps[i], speeds[i], w, h);
            curve.Points.Add(new Point(x, y));
            fillPoly.Points.Add(new Point(x, y));
        }

        var (lastX, _) = FanDataToCanvas(temps[4], speeds[4], w, h);
        fillPoly.Points.Add(new Point(lastX, FanPadT + plotH));

        RadeonFanCurveCanvas.Children.Add(fillPoly);
        RadeonFanCurveCanvas.Children.Add(curve);

        // Draw 5 draggable handles + live coordinate labels right on the graph!
        for (int i = 0; i < 5; i++)
        {
            bool isDragged = i == _draggedFanPointIndex;
            var (x, y) = FanDataToCanvas(temps[i], speeds[i], w, h);
            double r = isDragged ? 7.5 : 5.8;

            var dot = new Ellipse
            {
                Width = r * 2,
                Height = r * 2,
                Fill = new SolidColorBrush(isDragged ? Color.FromRgb(255, 140, 66) : (curveActive ? Color.FromRgb(86, 194, 214) : Color.FromRgb(120, 128, 145))),
                Stroke = new SolidColorBrush(isDragged ? Colors.White : Color.FromRgb(20, 23, 29)),
                StrokeThickness = isDragged ? 2.2 : 1.6
            };
            Canvas.SetLeft(dot, x - r);
            Canvas.SetTop(dot, y - r);
            RadeonFanCurveCanvas.Children.Add(dot);

            if (curveActive || isDragged)
            {
                var ptLabel = new TextBlock
                {
                    Text = $"{temps[i]}°/{speeds[i]}%",
                    FontSize = isDragged ? 10.5 : 9.5,
                    FontWeight = isDragged ? FontWeights.Bold : FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(isDragged ? Color.FromRgb(255, 180, 100) : Color.FromRgb(200, 212, 226))
                };
                Canvas.SetLeft(ptLabel, Math.Clamp(x - 20, FanPadL + 2, w - FanPadR - 46));
                Canvas.SetTop(ptLabel, Math.Max(2, y - 20));
                RadeonFanCurveCanvas.Children.Add(ptLabel);
            }
        }
    }

    private async void CheckUpdatesNow_Click(object sender, RoutedEventArgs e)
    {
        await _vm.CheckForUpdatesAsync(silentIfUpToDate: false);
    }

    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            $"Vuoi scaricare e installare automaticamente l'aggiornamento?\n\n{_vm.UpdateBannerText}\n\nTutti i tuoi profili CO/OC e le impostazioni salvate rimarranno intatti. RyzenTuner si riavvierà automaticamente al termine.",
            "RyzenTuner — Aggiornamento Automatico",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        var (restarting, msg) = await _vm.InstallAvailableUpdateAsync();
        if (!restarting)
        {
            MessageBox.Show(msg, "RyzenTuner — Aggiornamento", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenReleaseNotes_Click(object sender, RoutedEventArgs e)
    {
        Services.SecurityHelper.OpenHttpsUrlDeElevated(_vm.LatestReleasePageUrl);
    }

    private void DismissUpdateBanner_Click(object sender, RoutedEventArgs e) => _vm.DismissUpdateBanner();

    private void ExportDiagnosticBundle_Click(object sender, RoutedEventArgs e)
    {
        string safeCpu = new string(_vm.Topology.SafetyEnvelope.Codename.Where(char.IsLetterOrDigit).ToArray());
        if (string.IsNullOrWhiteSpace(safeCpu)) safeCpu = "Ryzen";
        var dialog = new SaveFileDialog
        {
            Title = "Esporta Bundle Diagnostico Watchdog (.zip)",
            Filter = "Archivio Diagnostico (*.zip)|*.zip",
            FileName = $"RyzenTuner_Diag_{safeCpu}_{DateTime.Now:yyyyMMdd_HHmm}.zip"
        };
        if (dialog.ShowDialog() == true)
        {
            try
            {
                var (ticketId, zipPath) = _vm.ExportDiagnosticBundleZip(dialog.FileName);
                MessageBox.Show(
                    $"Bundle diagnostico salvato!\n\nCodice Ticket: {ticketId}\nFile: {zipPath}\n\nContiene: system_diagnostics.json, smu_raw_dump.txt e watchdog.log (senza nomi utente né URL privati).",
                    "RyzenTuner — Watchdog Diagnostico",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Impossibile esportare il log diagnostico:\n{ex.Message}", "Watchdog Diagnostico", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private async void UploadDiagnosticReport_Click(object sender, RoutedEventArgs e)
    {
        var (success, msg) = await _vm.UploadDiagnosticReportAsync();
        MessageBox.Show(
            msg,
            "RyzenTuner — Watchdog Telemetria",
            MessageBoxButton.OK,
            success ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void VfCurveCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => RenderVfCurve(_vm.VfCurvePoints);

    private void RenderVfCurve(IReadOnlyList<VfCurvePoint> points)
    {
        if (VfCurveCanvas == null || points == null || points.Count < 2) return;
        double w = VfCurveCanvas.ActualWidth;
        double h = VfCurveCanvas.ActualHeight;
        if (w < 60 || h < 40) return;

        VfCurveCanvas.Children.Clear();
        const double padL = 38, padR = 12, padT = 10, padB = 22;
        double plotW = Math.Max(20, w - padL - padR);
        double plotH = Math.Max(20, h - padT - padB);

        double minF = points[0].FrequencyMHz;
        double maxF = Math.Max(minF + 100, points[^1].FrequencyMHz);
        double minV = 0.75;
        double maxV = 1.45;

        // Horizontal grid lines + Voltage labels
        for (int i = 0; i <= 3; i++)
        {
            double v = minV + (maxV - minV) * (i / 3.0);
            double y = padT + plotH - ((v - minV) / (maxV - minV)) * plotH;
            VfCurveCanvas.Children.Add(new Line
            {
                X1 = padL, X2 = w - padR, Y1 = y, Y2 = y,
                Stroke = new SolidColorBrush(Color.FromRgb(38, 43, 55)),
                StrokeThickness = 1
            });
            var lbl = new TextBlock { Text = $"{v:F2}V", FontSize = 9.5, Foreground = new SolidColorBrush(Color.FromRgb(123, 132, 148)) };
            Canvas.SetLeft(lbl, 2);
            Canvas.SetTop(lbl, y - 7);
            VfCurveCanvas.Children.Add(lbl);
        }

        // Red Clock Stretching zone highlight
        var firstStretch = points.FirstOrDefault(p => p.IsClockStretchZone);
        if (firstStretch != null)
        {
            double sx = padL + ((firstStretch.FrequencyMHz - minF) / (maxF - minF)) * plotW;
            var zone = new Rectangle
            {
                Width = Math.Max(4, (w - padR) - sx),
                Height = plotH,
                Fill = new SolidColorBrush(Color.FromArgb(42, 224, 93, 102))
            };
            Canvas.SetLeft(zone, sx);
            Canvas.SetTop(zone, padT);
            VfCurveCanvas.Children.Add(zone);
        }

        var stockLine = new Polyline
        {
            Stroke = new SolidColorBrush(Color.FromRgb(86, 194, 214)),
            StrokeThickness = 1.8,
            StrokeDashArray = new DoubleCollection { 4, 3 }
        };
        var tunedLine = new Polyline
        {
            Stroke = new SolidColorBrush(Color.FromRgb(255, 123, 41)),
            StrokeThickness = 2.2
        };

        foreach (var pt in points)
        {
            double x = padL + ((pt.FrequencyMHz - minF) / (maxF - minF)) * plotW;
            double yStock = padT + plotH - Math.Clamp((pt.StockVoltageV - minV) / (maxV - minV), 0, 1) * plotH;
            double yTuned = padT + plotH - Math.Clamp((pt.TunedVoltageV - minV) / (maxV - minV), 0, 1) * plotH;
            stockLine.Points.Add(new Point(x, yStock));
            tunedLine.Points.Add(new Point(x, yTuned));
        }

        VfCurveCanvas.Children.Add(stockLine);
        VfCurveCanvas.Children.Add(tunedLine);

        // X-axis min/mid/max MHz labels
        foreach (double f in new[] { minF, (minF + maxF) / 2.0, maxF })
        {
            double x = padL + ((f - minF) / (maxF - minF)) * plotW;
            var lbl = new TextBlock { Text = $"{f:F0}", FontSize = 9.5, Foreground = new SolidColorBrush(Color.FromRgb(123, 132, 148)) };
            Canvas.SetLeft(lbl, Math.Clamp(x - 14, padL, w - 34));
            Canvas.SetTop(lbl, h - 16);
            VfCurveCanvas.Children.Add(lbl);
        }
    }

    private void UnlockEnthusiast_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.UnlockEnthusiastLab())
        {
            RenderVfCurve(_vm.VfCurvePoints);
        }
    }

    private void LockEnthusiast_Click(object sender, RoutedEventArgs e) => _vm.LockEnthusiastLab();
    private void RefreshBiosSync_Click(object sender, RoutedEventArgs e) => _vm.RefreshBiosSmuSync();
    private void ImportBiosCo_Click(object sender, RoutedEventArgs e) => _vm.ImportLiveBiosCoToCurrentProfile();
    private void RefreshCppc_Click(object sender, RoutedEventArgs e) => _vm.RefreshCppcAndCcdHotspots();
    private void RefreshRamTimings_Click(object sender, RoutedEventArgs e) => _vm.RefreshMemoryTimings();
    private void RebuildVfCurve_Click(object sender, RoutedEventArgs e) => _vm.RebuildVfCurve();
    private void ReadCurveShaper_Click(object sender, RoutedEventArgs e) => _vm.ReadCurveShaperLive();

    private void ApplyCurveShaper_Click(object sender, RoutedEventArgs e)
    {
        var res = _vm.ApplyCurveShaperLive();
        MessageBox.Show(res.Message, "Zen 5 Curve Shaper", MessageBoxButton.OK, res.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void ApplyCcdOc_Click(object sender, RoutedEventArgs e)
    {
        var res = _vm.ApplyAsymmetricCcdOcLive();
        MessageBox.Show(res.Message, "Overclock Asimmetrico CCD", MessageBoxButton.OK, res.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void ApplySingleCoreOc_Click(object sender, RoutedEventArgs e)
    {
        var res = _vm.ApplySingleCoreOcLive();
        MessageBox.Show(res.Message, "Overclock Per-Core", MessageBoxButton.OK, res.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private async void StartDcfrTest_Click(object sender, RoutedEventArgs e)
    {
        _vm.ActiveNavIndex = 1;
        await _vm.StartDcfrIdleTransientDiagnosticAsync();
    }

    private async void StartVrmLlc_Click(object sender, RoutedEventArgs e)
    {
        await _vm.StartVrmLlcCalibrationAsync();
    }

    private void ExportCertificatePng_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Esporta Silicon Lottery Certificate (PNG)",
            Filter = "Immagine PNG (*.png)|*.png",
            FileName = $"RyzenTuner_SiliconCertificate_{DateTime.Now:yyyyMMdd_HHmm}.png"
        };

        if (dialog.ShowDialog() == true)
        {
            string hash = _vm.ExportSiliconCertificatePng(dialog.FileName);
            MessageBox.Show($"Silicon Lottery Certificate salvato con successo!\n\nFile: {dialog.FileName}\nSHA-256 Digest: {hash}", "RyzenTuner — Silicon Certificate", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void ApplyIgpuTune_Click(object sender, RoutedEventArgs e)
    {
        var res = _vm.ApplyIgpuTuningLive();
        MessageBox.Show(res.Message, "iGPU Radeon Tuner", MessageBoxButton.OK, res.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void CurveShaperPresetStock_Click(object sender, RoutedEventArgs e) => _vm.ApplyCurveShaperPreset("Stock");
    private void CurveShaperPresetAntiIdle_Click(object sender, RoutedEventArgs e) => _vm.ApplyCurveShaperPreset("AntiIdle");
    private void CurveShaperPresetGaming_Click(object sender, RoutedEventArgs e) => _vm.ApplyCurveShaperPreset("GamingBoost");
    private void ApplyRecommendedTrefi_Click(object sender, RoutedEventArgs e) => _vm.ApplyRecommendedTrefiToEditor();

    private void ExportFullBackup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Esporta Backup Completo RyzenTuner",
            Filter = "Archivio Backup RyzenTuner (*.zip)|*.zip",
            FileName = $"RyzenTuner_Backup_{DateTime.Now:yyyyMMdd_HHmm}.zip"
        };
        if (dlg.ShowDialog() == true)
        {
            var res = _vm.ExportFullBackupZip(dlg.FileName);
            MessageBox.Show(res.Message, "RyzenTuner — Backup Completo", MessageBoxButton.OK,
                res.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
    }

    private void ImportFullBackup_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Ripristina Backup Completo RyzenTuner",
            Filter = "Archivio Backup RyzenTuner (*.zip)|*.zip"
        };
        if (dlg.ShowDialog() == true)
        {
            var res = _vm.ImportFullBackupZip(dlg.FileName);
            MessageBox.Show(res.Message, "RyzenTuner — Ripristino Backup", MessageBoxButton.OK,
                res.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
    }

    // =========================================================================
    // v5.1.0 — DRAM OC LAB, AMD RADEON GPU LAB & HTML GUIDE HANDLERS
    // =========================================================================

    private void OpenHtmlGuide_Click(object sender, RoutedEventArgs e)
    {
        string htmlPath = System.IO.Path.Combine(AppContext.BaseDirectory, "GUIDA_COMPLETA.html");
        if (File.Exists(htmlPath))
        {
            Services.SecurityHelper.OpenLocalPathDeElevated(htmlPath);
        }
        else
        {
            MessageBox.Show("GUIDA_COMPLETA.html non trovato nella cartella del programma.", "RyzenTuner", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void GuideImage_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not Border b || b.Child is not Image img || img.Source == null) return;
        var viewer = new Window
        {
            Title = "RyzenTuner — Anteprima Screenshot (Clicca o premi ESC per chiudere)",
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            WindowState = WindowState.Maximized,
            Background = new SolidColorBrush(Color.FromRgb(12, 14, 18)),
            WindowStyle = WindowStyle.SingleBorderWindow,
            Content = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new Image
                {
                    Source = img.Source,
                    Stretch = Stretch.Uniform,
                    Margin = new Thickness(18)
                }
            }
        };
        RenderOptions.SetBitmapScalingMode(viewer, BitmapScalingMode.HighQuality);
        viewer.KeyDown += (_, ke) => { if (ke.Key == System.Windows.Input.Key.Escape) viewer.Close(); };
        viewer.MouseLeftButtonUp += (_, _) => viewer.Close();
        viewer.ShowDialog();
    }

    private void UnlockDramLab_Click(object sender, RoutedEventArgs e) => _vm.UnlockDramLab();
    private void LockDramLab_Click(object sender, RoutedEventArgs e) => _vm.LockDramLab();
    private void DetectRamSpd_Click(object sender, RoutedEventArgs e) => _vm.DetectPhysicalRamStickAndRecommendPreset(autoSelectPreset: true);
    private void CopyPresetToManualDram_Click(object sender, RoutedEventArgs e) => _vm.CopySelectedPresetToManualEditor();
    private void ApplyDramAiPreset_Click(object sender, RoutedEventArgs e) => _vm.SelectAiCalibratedDramPreset();
    private void SwitchDramSheetRyzenMaster_Click(object sender, RoutedEventArgs e) => _vm.DramSheetUseRyzenMasterView = true;
    private void SwitchDramSheetBios_Click(object sender, RoutedEventArgs e) => _vm.DramSheetUseRyzenMasterView = false;

    private void CopyDramSheet_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_vm.ActiveDramSheetPreview))
        {
            try
            {
                Clipboard.SetText(_vm.ActiveDramSheetPreview);
                string kind = _vm.DramSheetUseRyzenMasterView ? "AMD Ryzen Master (1:1)" : "BIOS UEFI";
                MessageBox.Show($"Scheda {kind} copiata negli appunti!", "DRAM OC Lab", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch { }
        }
    }

    private void RecalculateDramFromLiveKit_Click(object sender, RoutedEventArgs e)
    {
        _vm.RecalculateDramFromLiveKit();
    }

    private void OpenRyzenMasterDramHelper_Click(object sender, RoutedEventArgs e)
    {
        var cfg = _vm.BuildActiveDramConfigPreset();
        var entries = _vm.GetActiveRyzenMasterEntries();
        string fullSheet = Services.DramPresetLibrary.GenerateRyzenMasterSheet(cfg, _vm.Topology, _vm.DramStick, _vm.MemoryTimings);
        var helper = new RyzenMasterDramHelperWindow(cfg.Name, entries, fullSheet, () => _vm.TryLaunchRyzenMaster());
        helper.Show();
    }

    private void SaveDramProfile_Click(object sender, RoutedEventArgs e)
    {
        var (_, sheetPath, cfg) = _vm.SaveActiveDramProfileAndSheet();
        MessageBox.Show(
            $"Profilo DRAM salvato ({cfg.TargetSpeedMtps} CL{cfg.Tcl}-{cfg.Trcdrd}-{cfg.Trp}-{cfg.Tras} @ {cfg.VdimmVolts:F2}V)!\n\nScheda pronta salvata in:\n{sheetPath}\n\nNota tecnica: i timing DDR4/DDR5 richiedono il training AGESA al riavvio — usa 'Riavvia nel BIOS UEFI' oppure apri AMD Ryzen Master ufficiale per applicarli in sicurezza.",
            "DRAM OC Lab — Profilo Salvato",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private void RebootToUefiBios_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            "Vuoi salvare la scheda DRAM e riavviare il PC entrando DIRETTAMENTE nel BIOS UEFI?\n\n(Consiglio: fotografa i valori mostrati nella scheda prima di confermare, così li inserisci al volo nel BIOS senza premere Canc/F2.)",
            "DRAM OC Lab — Riavvio Diretto nel BIOS UEFI",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        var (ok, msg) = _vm.RebootDirectlyToUefiBios();
        if (!ok)
        {
            MessageBox.Show(msg, "Riavvio UEFI", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ExportDramBiosSheet_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Esporta Scheda BIOS DRAM",
            Filter = "File di testo (*.txt)|*.txt",
            FileName = $"RyzenTuner_DRAM_BIOS_{DateTime.Now:yyyyMMdd_HHmm}.txt"
        };
        if (dialog.ShowDialog() == true)
        {
            File.WriteAllText(dialog.FileName, _vm.DramBiosSheetPreview);
            MessageBox.Show($"Scheda DRAM BIOS salvata in:\n{dialog.FileName}", "DRAM OC Lab", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void ExportDramJson_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Esporta Profilo DRAM (.json)",
            Filter = "Profilo JSON (*.json)|*.json",
            FileName = $"RyzenTuner_DRAM_{DateTime.Now:yyyyMMdd_HHmm}.json"
        };
        if (dialog.ShowDialog() == true)
        {
            _vm.ExportDramProfileJson(dialog.FileName);
            MessageBox.Show($"Profilo DRAM salvato in:\n{dialog.FileName}", "DRAM OC Lab", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async void RunDramTest_Click(object sender, RoutedEventArgs e)
    {
        await _vm.RunDramStabilityTestAsync();
    }

    private void UnlockRadeonLab_Click(object sender, RoutedEventArgs e)
    {
        _vm.UnlockRadeonLab();
        Dispatcher.BeginInvoke(RenderRadeonFanCurve);
    }
    private void LockRadeonLab_Click(object sender, RoutedEventArgs e) => _vm.LockRadeonLab();
    private void SyncRadeonFromDriver_Click(object sender, RoutedEventArgs e) => _vm.SyncRadeonFromDriverLive();
    private void FanPresetQuiet_Click(object sender, RoutedEventArgs e) => _vm.ApplyRadeonFanPreset("Silenziosa");
    private void FanPresetBalanced_Click(object sender, RoutedEventArgs e) => _vm.ApplyRadeonFanPreset("Bilanciata");
    private void FanPresetGaming_Click(object sender, RoutedEventArgs e) => _vm.ApplyRadeonFanPreset("Gaming");
    private void ApplyRadeonAiSweetSpot_Click(object sender, RoutedEventArgs e) => _vm.ApplyRadeonAiSweetSpot();
    private void ReportGpuCrash_Click(object sender, RoutedEventArgs e) => _vm.RecordRadeonStabilityOutcome(stable: false);

    private void ApplyRadeonLive_Click(object sender, RoutedEventArgs e)
    {
        var prevSnapshot = _vm.CaptureCurrentRadeonSnapshot();
        bool needsDeadMan = _vm.ShouldTriggerRadeonDeadManSwitch();
        string diffSummary = _vm.PendingGpuDiffText;

        var res = _vm.ApplyRadeonProfileLive();
        if (res.Success && !res.SimulatedOnly && needsDeadMan)
        {
            var dlg = new StabilityConfirmDialog("Conferma Stabilità GPU (Radeon ADLX)", diffSummary, timeoutSeconds: 15)
            {
                Owner = this
            };
            bool confirmed = dlg.ShowDialog() == true && dlg.UserConfirmed;
            if (!confirmed)
            {
                string rb = _vm.RollbackRadeonToSnapshot(prevSnapshot);
                MessageBox.Show(rb, "Radeon GPU Lab — Ripristino Automatico", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        MessageBox.Show(res.Message, "Radeon GPU Lab — Applica Live", MessageBoxButton.OK, res.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void ResetRadeonStock_Click(object sender, RoutedEventArgs e)
    {
        var res = _vm.ResetRadeonToStockLive();
        MessageBox.Show(res.Message, "Radeon GPU Lab — Stock", MessageBoxButton.OK, res.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void DownloadGpuTool_Click(object sender, RoutedEventArgs e)
    {
        string url = _vm.GetSelectedGpuToolDownloadUrl();
        Services.SecurityHelper.OpenHttpsUrlDeElevated(url);
    }

    private void BrowseGpuTool_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Seleziona eseguibile Benchmark GPU (Superposition / FurMark 2 / Heaven)",
            Filter = "Eseguibili (*.exe)|*.exe"
        };
        if (dialog.ShowDialog() == true)
        {
            _vm.GpuToolExecutablePath = dialog.FileName;
        }
    }

    private async void RunRadeonStress_Click(object sender, RoutedEventArgs e) => await _vm.RunRadeonLiveStressAndTrainAiAsync();
    private async void RunRadeonAutoTuner_Click(object sender, RoutedEventArgs e) => await _vm.RunRadeonAutoUndervoltTunerAsync();

    private void ExportRadeonXml_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Esporta Profilo AMD Software: Adrenalin Edition (.xml)",
            Filter = "Profilo Adrenalin XML (*.xml)|*.xml",
            FileName = $"RyzenTuner_Radeon_Adrenalin_{DateTime.Now:yyyyMMdd_HHmm}.xml"
        };
        if (dialog.ShowDialog() == true)
        {
            _vm.ExportRadeonAdrenalinXml(dialog.FileName);
            MessageBox.Show($"Profilo AMD Adrenalin salvato in:\n{dialog.FileName}\n\nImportalo in AMD Software: Adrenalin → Prestazioni → Ottimizzazione → Importa Profilo.", "Radeon GPU Lab", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    // =========================================================================
    // EZ MODE <-> ADVANCED MODE + IT/EN LANGUAGE + NVIDIA LAB + BEFORE/AFTER
    // =========================================================================
    private void ToggleUiMode_Click(object sender, RoutedEventArgs e) => _vm.ToggleUiMode();

    private void ToggleUiLanguage_Click(object sender, RoutedEventArgs e)
    {
        _vm.ToggleUiLanguage();
        _vm.Loc.ApplyToVisualTree(this);
    }

    private void SaveRadeonProfile_Click(object sender, RoutedEventArgs e) => _vm.SaveCurrentRadeonProfileExplicit();

    private void NewRadeonProfile_Click(object sender, RoutedEventArgs e) => _vm.CreateNewRadeonSavedProfile(_vm.NewRadeonProfileName);

    private void DeleteRadeonProfile_Click(object sender, RoutedEventArgs e) => _vm.DeleteSelectedRadeonSavedProfile();

    private void SaveNvidiaProfile_Click(object sender, RoutedEventArgs e) => _vm.SaveCurrentNvidiaProfileExplicit();

    private void NewNvidiaProfile_Click(object sender, RoutedEventArgs e) => _vm.CreateNewNvidiaSavedProfile(_vm.NewRadeonProfileName);

    private void DeleteNvidiaProfile_Click(object sender, RoutedEventArgs e) => _vm.DeleteSelectedNvidiaSavedProfile();

    private void ApplyNvidiaLive_Click(object sender, RoutedEventArgs e) => _vm.ApplyNvidiaProfileLive();

    private void ResetNvidiaStock_Click(object sender, RoutedEventArgs e) => _vm.ResetNvidiaToStockLive();

    private void LoadNvidiaSafePreset_Click(object sender, RoutedEventArgs e) => _vm.LoadNvidiaGamingSafePreset();

    private async void CompareSaveBefore_Click(object sender, RoutedEventArgs e) => await _vm.CaptureBeforeBaselineAsync();

    private async void CompareMeasureAfter_Click(object sender, RoutedEventArgs e) => await _vm.MeasureAfterCompareAsync();

    private void CompareCopyMd_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_vm.CompareReport.MarkdownReport))
        {
            Clipboard.SetText(_vm.CompareReport.MarkdownReport);
            MessageBox.Show("Report Prima vs Dopo copiato negli appunti!", "RyzenTuner", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void CompareReset_Click(object sender, RoutedEventArgs e) => _vm.ResetBeforeAfterCompare();

    private void EzApplyPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string key)
        {
            _vm.ApplyEzProfilePreset(key);
        }
    }

    private async void EzAutoCalibrate_Click(object sender, RoutedEventArgs e) => await _vm.RunEzOneClickAutoCalibrateAsync();

    private void EzApplyRadeonSafe_Click(object sender, RoutedEventArgs e) => _vm.ApplyEzRadeonSafeTuning();

    private void EzRestoreStock_Click(object sender, RoutedEventArgs e) => _vm.RestoreEverythingToStockFromEz();

    private void EzOpenGpuLab_Click(object sender, RoutedEventArgs e) => _vm.OpenGpuLabFromEz();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref NativeMonitorInfo lpmi);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct NativeMonitorInfo
    {
        public uint cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    private Rect GetCurrentMonitorWorkAreaDip()
    {
        try
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                IntPtr hMon = MonitorFromWindow(hwnd, 2u); // MONITOR_DEFAULTTONEAREST
                var mi = new NativeMonitorInfo { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NativeMonitorInfo>() };
                if (hMon != IntPtr.Zero && GetMonitorInfoW(hMon, ref mi))
                {
                    var source = PresentationSource.FromVisual(this);
                    if (source?.CompositionTarget != null)
                    {
                        var m = source.CompositionTarget.TransformFromDevice;
                        Point tl = m.Transform(new Point(mi.rcWork.Left, mi.rcWork.Top));
                        Point br = m.Transform(new Point(mi.rcWork.Right, mi.rcWork.Bottom));
                        double w = br.X - tl.X;
                        double h = br.Y - tl.Y;
                        if (w >= 640 && h >= 480)
                        {
                            return new Rect(tl.X, tl.Y, w, h);
                        }
                    }
                }
            }
        }
        catch { }
        return SystemParameters.WorkArea;
    }

    private void ApplyWindowSizeForUiMode(bool isEasyMode)
    {
        try
        {
            // Keep the window strictly on the CURRENT monitor (Monitor 1, 2, 3...) — never snap back to Primary Monitor!
            Rect workArea = GetCurrentMonitorWorkAreaDip();
            double prevCenterX = IsLoaded ? (Left + (ActualWidth > 100 ? ActualWidth : Width) / 2.0) : (workArea.Left + workArea.Width / 2.0);
            double prevCenterY = IsLoaded ? (Top + (ActualHeight > 100 ? ActualHeight : Height) / 2.0) : (workArea.Top + workArea.Height / 2.0);

            if (isEasyMode)
            {
                if (WindowState == WindowState.Normal && Width >= 1100 && Height >= 720)
                {
                    _savedAdvancedWidth = Width;
                    _savedAdvancedHeight = Height;
                }
                if (WindowState == WindowState.Maximized)
                {
                    WindowState = WindowState.Normal;
                }
                MinWidth = 860;
                MinHeight = 600;
                Width = Math.Min(960, Math.Max(860, workArea.Width - 60));
                Height = Math.Min(690, Math.Max(600, workArea.Height - 60));
            }
            else
            {
                MinWidth = 1120;
                MinHeight = 740;
                if (WindowState == WindowState.Normal)
                {
                    Width = Math.Min(Math.Max(1120, _savedAdvancedWidth), workArea.Width - 30);
                    Height = Math.Min(Math.Max(740, _savedAdvancedHeight), workArea.Height - 30);
                }
            }

            if (WindowState == WindowState.Normal && IsLoaded)
            {
                double desiredLeft = prevCenterX - Width / 2.0;
                double desiredTop = prevCenterY - Height / 2.0;
                Left = Math.Clamp(desiredLeft, workArea.Left, Math.Max(workArea.Left, workArea.Right - Width));
                Top = Math.Clamp(desiredTop, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - Height));
            }
        }
        catch { }
    }

    // ═══════════════════════════════════════════════════════════════════════════════
    // GPU LAB: VRAM PERFORMANCE-FIRST AUTO-TUNER HANDLERS
    // ═══════════════════════════════════════════════════════════════════════════════

    private async void StartVramAntiEcc_Click(object sender, RoutedEventArgs e)
    {
        if (_vm != null) await _vm.RunVramAntiEccAutoTunerAsync();
    }

    private void CancelVramAntiEcc_Click(object sender, RoutedEventArgs e)
    {
        _vm?.CancelVramAntiEccAutoTuner();
    }

    // ═══════════════════════════════════════════════════════════════════════════════
    // PURE-SILICON SUITE v5.2.0: DRAM MICRO-BENCH, IDLE C-STATE CO & .RTPROFILE
    // ═══════════════════════════════════════════════════════════════════════════════

    private async void RunDramMicroBench_Click(object sender, RoutedEventArgs e)
    {
        if (_vm != null) await _vm.RunDramMicroBenchAsync();
    }

    private void CancelDramMicroBench_Click(object sender, RoutedEventArgs e)
    {
        _vm?.CancelDramMicroBench();
    }

    private void SaveDramMicroBenchBaseline_Click(object sender, RoutedEventArgs e)
    {
        _vm?.SaveDramMicroBenchBaseline();
    }

    private async void StartIdleCStateVerify_Click(object sender, RoutedEventArgs e)
    {
        if (_vm != null) await _vm.StartIdleCStateVerifyAsync();
    }

    private void StopIdleCStateVerify_Click(object sender, RoutedEventArgs e)
    {
        _vm?.CancelIdleCStateVerify();
    }

    private void ApplyIdleBackoff_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        string msg = _vm.ApplyIdleRecommendedBackoff();
        MessageBox.Show(msg, "RyzenTuner — Backoff Idle C-State", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ExportShareableProfile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Esporta Profilo Hardware Condivisibile (.rtprofile)",
            Filter = "RyzenTuner Shareable Profile (*.rtprofile)|*.rtprofile",
            FileName = $"RyzenTuner_{( _vm.SelectedProfile?.Name ?? "Profile").Replace(' ', '_')}.rtprofile"
        };
        if (dialog.ShowDialog() == true)
        {
            string msg = _vm.ExportShareableProfile(dialog.FileName);
            MessageBox.Show(msg, "RyzenTuner — Esporta .rtprofile", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void ImportShareableProfile_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Importa Profilo Hardware Condivisibile (.rtprofile)",
            Filter = "RyzenTuner Shareable Profile (*.rtprofile)|*.rtprofile"
        };
        if (dialog.ShowDialog() == true)
        {
            var res = _vm.ImportShareableProfile(dialog.FileName);
            MessageBox.Show(res.Message, "RyzenTuner — Importa .rtprofile", MessageBoxButton.OK,
                res.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
    }

    private async void DownloadYCruncher_Click(object sender, RoutedEventArgs e)
    {
        var res = await _vm.DownloadOrOpenYCruncherAsync();
        MessageBox.Show(res.Message, "RyzenTuner — y-cruncher", MessageBoxButton.OK,
            res.Success ? MessageBoxImage.Information : MessageBoxImage.Information);
    }

    private void ImportYCruncherZip_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Seleziona archivio ufficiale y-cruncher (.zip)",
            Filter = "Archivio ZIP (*.zip)|*.zip"
        };
        if (dialog.ShowDialog() == true)
        {
            var res = _vm.ImportYCruncherZip(dialog.FileName);
            MessageBox.Show(res.Message, "RyzenTuner — Importa y-cruncher", MessageBoxButton.OK,
                res.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
    }

    private void ApplyYCruncherPreset_Click(object sender, RoutedEventArgs e)
    {
        string msg = _vm.ApplySelectedYCruncherPreset();
        MessageBox.Show(msg, "RyzenTuner — Preset y-cruncher", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ApplyX3dThermalPreset_Click(object sender, RoutedEventArgs e)
    {
        string msg = _vm.ApplySelectedX3dThermalPreset();
        MessageBox.Show(msg, "RyzenTuner — X3D Pro Optimizer", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void RefreshX3dHealth_Click(object sender, RoutedEventArgs e) => _vm.RefreshX3dPlatformHealth();

    private void FixX3dBalancedPlan_Click(object sender, RoutedEventArgs e)
    {
        string msg = _vm.FixBalancedPowerPlanForX3d();
        MessageBox.Show(msg, "RyzenTuner — X3D Core Parking", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ApplyCcd0Co_Click(object sender, RoutedEventArgs e) => _vm.ApplyCcdBulkCo(0, _vm.Ccd0BulkCoValue);
    private void ApplyCcd1Co_Click(object sender, RoutedEventArgs e) => _vm.ApplyCcdBulkCo(1, _vm.Ccd1BulkCoValue);

    private void OpenHypeBoost_Click(object sender, RoutedEventArgs e)
    {
        string msg = _vm.LaunchHypeBoostCompanion();
        if (!_vm.IsHypeBoostInstalled)
        {
            MessageBox.Show(msg, "HypeSuite — HypeBoost", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
}
