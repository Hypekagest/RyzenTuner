using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using RyzenTuner.Models;
using RyzenTuner.ViewModels;

namespace RyzenTuner;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyDarkWindowFrame();
        StateChanged += (_, _) => UpdateWindowChromeState();
        UpdateWindowChromeState();

        _vm = new MainViewModel();
        DataContext = _vm;

        _vm.TelemetrySampled += (_, sample) =>
        {
            ClockChart.AddSample(sample.AvgClock, sample.PeakClock);
            LoadChart.AddSample(sample.AvgLoad);
            VdroopChart.AddSample(sample.VdroopMv, sample.TempC);
        };

        ClockChart.AddSample(_vm.AverageClockMHz, _vm.PeakClockMHz);
        LoadChart.AddSample(_vm.AverageLoadPercent);
        VdroopChart.AddSample(_vm.ProTelemetry.CurrentVdroopMv, _vm.LiveTempValue);

        Loaded += async (_, _) =>
        {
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

            if (!App.IsStartupLaunch)
            {
                var crashCp = _vm.PendingCrashCheckpoint;
                if (crashCp != null)
                {
                    var (safeFreq, resumeFreq, _) = _vm.RecoverStableStateFromCrashCheckpoint(crashCp);
                    string tunerName = crashCp.TunerKind.Equals("GamingOc", StringComparison.OrdinalIgnoreCase)
                        ? "Gaming OC Auto"
                        : "Auto-Tuner All-Core OC";

                    string crashDetail = crashCp.Phase == "Stage1Core"
                        ? $"Core #{crashCp.AttemptedCoreIndex} (CO {crashCp.AttemptedCoreCo})"
                        : $"{crashCp.AttemptedFreqMHz} MHz";

                    var choice = MessageBox.Show(
                        $"Rilevato riavvio imprevisto durante {tunerName} ({crashDetail}).\n\n" +
                        $"Tutti i progressi fino all'ultimo step stabile ({safeFreq} MHz) e i CO verificati sono già stati recuperati e salvati automaticamente.\n\n" +
                        $"Vuoi RIPRENDERE subito la doppia verifica 2/2 da {resumeFreq} MHz (saltando gli step già superati)?\n" +
                        $"• SÌ = Riprendi verifica 2/2 da {resumeFreq} MHz\n" +
                        $"• NO = Mantieni e carica l'ultimo step stabile salvato ({safeFreq} MHz)",
                        "RyzenTuner — Crash Recovery Automatico",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);

                    if (choice == MessageBoxResult.Yes)
                    {
                        _vm.ActiveNavIndex = 2;
                        if (crashCp.TunerKind.Equals("GamingOc", StringComparison.OrdinalIgnoreCase))
                        {
                            await _vm.StartPerCoreGamingOcAsync(crashCp);
                        }
                        else
                        {
                            await _vm.StartAllCoreAutoTuneAsync(crashCp);
                        }
                    }
                    else
                    {
                        _vm.DiscardCrashCheckpoint();
                        _vm.ApplyActiveModeToSmu();
                    }
                }
            }
        };

        Closed += (_, _) => _vm.Dispose();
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

        var res = _vm.ApplyActiveModeToSmu();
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

    private async void StartBenchmark_Click(object sender, RoutedEventArgs e) => await _vm.StartBenchmarkAsync();
    private void StopBenchmark_Click(object sender, RoutedEventArgs e) => _vm.StopBenchmark();
    private void SetBaseline_Click(object sender, RoutedEventArgs e) => _vm.SetSelectedBenchmarkAsBaseline();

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
        try { Process.Start(new ProcessStartInfo { FileName = "https://pawnio.eu/", UseShellExecute = true }); }
        catch { }
    }

    private void OpenGitHubRepo_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo { FileName = "https://github.com/Hypekagest/RyzenTuner", UseShellExecute = true }); }
        catch { }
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
            Process.Start(new ProcessStartInfo { FileName = _vm.ModulesFolderPath, UseShellExecute = true });
        }
        catch { }
    }

    private void OpenProfilesFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_vm.ProfilesFolderPath);
            Process.Start(new ProcessStartInfo { FileName = _vm.ProfilesFolderPath, UseShellExecute = true });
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
}
