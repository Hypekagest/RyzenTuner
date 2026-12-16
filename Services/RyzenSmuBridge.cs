using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Principal;
using Microsoft.Win32;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class LiveHardwareSensors
{
    public bool IsLiveSmuData { get; init; }
    public double? TctlTempC { get; init; }
    public double? VcoreVolts { get; init; }
    public double? RequestedVidVolts { get; init; }
    public double? PackagePowerWatts { get; init; }
    public double? TdcAmps { get; init; }
    public double? EdcAmps { get; init; }
    public double? VsocVolts { get; init; }
    public double? FclkMHz { get; init; }
    public double? UclkMHz { get; init; }
    public double? MclkMHz { get; init; }
    public double? VrmTempC { get; init; }
    public string SourceLabel { get; init; } = "Native Windows";
}

public sealed class SmuApplyResult
{
    public bool Success { get; init; }
    public bool SimulatedOnly { get; init; }
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// Safe, zero-WinRing0 live SMU hardware bridge for Ryzen 3000 / 5000 / 7000 / 9000.
/// Spawns the lightweight .NET Framework 4.8 helper (RyzenTuner.SmuHost.exe) so legacy
/// ZenStates-Core.dll runs natively under net48 (resolving the .NET 10 Mutex ctor mismatch)
/// with LoadInpOutDriver=false (100% PawnIO), while enforcing RyzenSafetyEnvelope clamps
/// in-process before EVERY command.
/// </summary>
public sealed class RyzenSmuBridge : IDisposable
{
    private readonly CpuTopologyInfo _topology;
    private readonly object _ipcLock = new();
    private Process? _hostProcess;
    private string _lastInitDiagnostic = string.Empty;

    public string ModulesDirectory { get; }
    public bool IsRunningAsAdmin { get; private set; }
    public bool PawnIoDriverInstalled { get; private set; }
    public bool ZenStatesCoreLoaded { get; private set; }
    public bool LiveSmuWriteReady { get; private set; }
    public string StatusSummary { get; private set; } = string.Empty;

    public RyzenSmuBridge(CpuTopologyInfo topology)
    {
        _topology = topology;
        ModulesDirectory = Path.Combine(AppContext.BaseDirectory, "Modules");
        try { Directory.CreateDirectory(ModulesDirectory); } catch { }
        Initialize();
    }

    public void Initialize()
    {
        lock (_ipcLock)
        {
            DisposeHostProcessLocked();
            _lastInitDiagnostic = string.Empty;
            IsRunningAsAdmin = CheckIsAdministrator();
            PawnIoDriverInstalled = CheckPawnIoInstalled();

            string zenDll = FindFile("ZenStates-Core.dll");
            string hostExe = Path.Combine(AppContext.BaseDirectory, "RyzenTuner.SmuHost.exe");

            if (!string.IsNullOrEmpty(zenDll) &&
                File.Exists(hostExe) &&
                _topology.IsAmdRyzen &&
                _topology.Generation != RyzenGeneration.Unknown)
            {
                TryStartHostLocked(hostExe, zenDll);
            }
            else if (!string.IsNullOrEmpty(zenDll) && !File.Exists(hostExe))
            {
                _lastInitDiagnostic = "RyzenTuner.SmuHost.exe non trovato accanto all'applicazione.";
            }

            LiveSmuWriteReady = ZenStatesCoreLoaded && _topology.Generation != RyzenGeneration.Unknown;

            if (LiveSmuWriteReady)
            {
                StatusSummary = $"SMU LIVE ATTIVO via PawnIO + ZenStates-Core ({_topology.SafetyEnvelope.Codename}) — Scrittura live e sensori reali attivi!";
            }
            else if (!IsRunningAsAdmin && PawnIoDriverInstalled && !string.IsNullOrEmpty(zenDll))
            {
                StatusSummary = "PawnIO e ZenStates-Core rilevati, ma servono i privilegi di Amministratore: chiudi e riapri RyzenTuner come Amministratore.";
            }
            else if (PawnIoDriverInstalled && !string.IsNullOrEmpty(zenDll))
            {
                StatusSummary = $"PawnIO e ZenStates-Core trovati, ma inizializzazione SMU fallita: {_lastInitDiagnostic}";
            }
            else if (PawnIoDriverInstalled)
            {
                StatusSummary = "Driver firmato PawnIO rilevato! Clicca 'Scarica ZenStates-Core.dll' qui a destra per attivare il controllo SMU live.";
            }
            else
            {
                StatusSummary = "Modalità Sicura (Solo Lettura / BIOS Export). Clicca 'Installa PawnIO (1-Click)' e 'Scarica ZenStates-Core.dll' per abilitare lo SMU live senza WinRing0.";
            }
        }
    }

    public LiveHardwareSensors ReadLiveSensors()
    {
        if (LiveSmuWriteReady)
        {
            string? resp = SendCommand("SENSORS");
            if (!string.IsNullOrEmpty(resp) && resp.StartsWith("OK|", StringComparison.Ordinal))
            {
                string[] parts = resp.Split('|');
                double? temp = parts.Length > 1 ? ParseDouble(parts[1]) : null;
                double? vcore = parts.Length > 2 ? ParseDouble(parts[2]) : null;
                double? ppt = parts.Length > 3 ? ParseDouble(parts[3]) : null;
                double? tdc = parts.Length > 4 ? ParseDouble(parts[4]) : null;
                double? edc = parts.Length > 5 ? ParseDouble(parts[5]) : null;
                double? vid = parts.Length > 6 ? ParseDouble(parts[6]) : null;
                double? vsoc = parts.Length > 7 ? ParseDouble(parts[7]) : null;
                double? fclk = parts.Length > 8 ? ParseDouble(parts[8]) : null;
                double? uclk = parts.Length > 9 ? ParseDouble(parts[9]) : null;
                double? mclk = parts.Length > 10 ? ParseDouble(parts[10]) : null;
                double? vrmTemp = parts.Length > 11 ? ParseDouble(parts[11]) : null;

                if (temp.HasValue || vcore.HasValue || ppt.HasValue)
                {
                    return new LiveHardwareSensors
                    {
                        IsLiveSmuData = true,
                        TctlTempC = temp,
                        VcoreVolts = vcore,
                        RequestedVidVolts = vid,
                        PackagePowerWatts = ppt,
                        TdcAmps = tdc,
                        EdcAmps = edc,
                        VsocVolts = vsoc,
                        FclkMHz = fclk,
                        UclkMHz = uclk,
                        MclkMHz = mclk,
                        VrmTempC = vrmTemp,
                        SourceLabel = "SMU Live (PawnIO)"
                    };
                }
            }
        }

        return new LiveHardwareSensors
        {
            IsLiveSmuData = false,
            SourceLabel = "Native Windows (Zero-WinRing0)"
        };
    }

    /// <summary>
    /// Safely applies full PBO2 override (DisableOcMode + PPT/TDC/EDC + Tctl Thermal Limit + PBO Scalar + optional FMax)
    /// clamped strictly within RyzenSafetyEnvelope, overriding prior BIOS or Ryzen Master runtime limits.
    /// </summary>
    public SmuApplyResult ApplyPboLimits(
        int pptW,
        int tdcA,
        int edcA,
        int thermalLimitC = 0,
        int pboScalar = 1,
        int targetFmaxMHz = 0)
    {
        var env = _topology.SafetyEnvelope;
        int safePpt = env.ClampPpt(pptW);
        int safeTdc = env.ClampTdc(tdcA);
        int safeEdc = env.ClampEdc(edcA);
        int safeThm = thermalLimitC > 0 ? Math.Clamp(thermalLimitC, 60, env.HardMaxThermalC) : 0;
        int safeScalar = Math.Clamp(pboScalar, 1, 10);
        int safeFmax = targetFmaxMHz > 0 ? Math.Clamp(targetFmaxMHz, env.MinManualFreqMHz, env.HardMaxManualFreqMHz + 200) : 0;

        if (!LiveSmuWriteReady)
        {
            return new SmuApplyResult
            {
                Success = true,
                SimulatedOnly = true,
                Message = $"Profilo PBO2 validato (PPT {safePpt}W, TDC {safeTdc}A, EDC {safeEdc}A{(safeThm > 0 ? $", THM {safeThm}°C" : "")}). {StatusSummary}"
            };
        }

        string? resp = SendCommand($"PBO|{safePpt}|{safeTdc}|{safeEdc}|{safeThm}|{safeScalar}|{safeFmax}");
        if (!string.IsNullOrEmpty(resp) && resp.StartsWith("OK|", StringComparison.Ordinal))
        {
            string[] parts = resp.Split('|');
            bool okPpt = parts.Length > 1 && parts[1] == "1";
            bool okTdc = parts.Length > 2 && parts[2] == "1";
            bool okEdc = parts.Length > 3 && parts[3] == "1";
            bool okThm = parts.Length > 4 && parts[4] == "1";
            bool okScalar = parts.Length > 5 && parts[5] == "1";
            bool okFmax = parts.Length > 6 && parts[6] == "1";

            string extras = string.Empty;
            if (okThm) extras += $", THM={safeThm}°C";
            if (okScalar) extras += $", Scalar={safeScalar}x";
            if (okFmax) extras += $", FMax={safeFmax}MHz";

            return new SmuApplyResult
            {
                Success = okPpt || okTdc || okEdc || okThm || okScalar || okFmax,
                SimulatedOnly = false,
                Message = $"SMU Live override PBO2 applicato: PPT={safePpt}W ({(okPpt ? "OK" : "N/A")}), TDC={safeTdc}A ({(okTdc ? "OK" : "N/A")}), EDC={safeEdc}A ({(okEdc ? "OK" : "N/A")}){extras}."
            };
        }

        return new SmuApplyResult
        {
            Success = false,
            Message = $"Errore applicazione PBO2 SMU: {resp ?? "nessuna risposta da SmuHost"}"
        };
    }

    /// <summary>
    /// Safely applies per-core Curve Optimizer offsets clamped within the CPU's safe envelope.
    /// </summary>
    public SmuApplyResult ApplyPerCoreCurveOptimizer(IReadOnlyDictionary<int, int> offsets)
    {
        var env = _topology.SafetyEnvelope;
        if (!env.SupportsCurveOptimizer)
        {
            return new SmuApplyResult
            {
                Success = false,
                Message = $"Curve Optimizer per-core non è supportato su {env.Codename}."
            };
        }

        if (!LiveSmuWriteReady)
        {
            return new SmuApplyResult
            {
                Success = true,
                SimulatedOnly = true,
                Message = $"Curve Optimizer validato ({offsets.Count} core, range sicuro {env.MinCoOffset}..+{env.MaxCoOffset})."
            };
        }

        int applied = 0;
        foreach (var kv in offsets)
        {
            int safeCo = env.ClampCo(kv.Value);
            var mapping = _topology.CoreMappings.FirstOrDefault(m => m.PhysicalCoreIndex == kv.Key);
            uint ccd = (uint)(mapping?.CcdIndex ?? (kv.Key / 8));
            uint coreInCcd = (uint)(kv.Key % 8);

            string? resp = SendCommand($"CO|{coreInCcd}|{ccd}|{safeCo}");
            if (resp == "OK")
            {
                applied++;
            }
        }

        return new SmuApplyResult
        {
            Success = applied > 0,
            SimulatedOnly = false,
            Message = $"Curve Optimizer applicato LIVE su {applied}/{offsets.Count} core via SMU."
        };
    }

    /// <summary>
    /// Safely applies All-Core frequency and voltage (used by Manual OC and Hybrid OC P2),
    /// strictly enforcing X3D protection and voltage/frequency hardware ceilings.
    /// </summary>
    public SmuApplyResult ApplySafeAllCoreOc(int freqMHz, double voltageV)
    {
        var env = _topology.SafetyEnvelope;
        if (!env.SupportsManualAllCoreOc)
        {
            return new SmuApplyResult
            {
                Success = false,
                SimulatedOnly = true,
                Message = env.X3DProtectionNote
            };
        }

        int safeFreq = env.ClampFrequencyMHz(freqMHz);
        double safeVolt = env.ClampVoltage(voltageV);

        if (!LiveSmuWriteReady)
        {
            return new SmuApplyResult
            {
                Success = true,
                SimulatedOnly = true,
                Message = $"Target All-Core OC validato ({safeFreq} MHz @ {safeVolt:F3}V, entro limite sicuro {env.HardMaxVoltageV:F3}V)."
            };
        }

        uint vid = VoltsToSvi2Vid(safeVolt);
        string? resp = SendCommand($"OC|{safeFreq}|{vid}");
        if (resp == "OK")
        {
            return new SmuApplyResult
            {
                Success = true,
                SimulatedOnly = false,
                Message = $"All-Core OC applicato LIVE: {safeFreq} MHz @ {safeVolt:F3}V (VID 0x{vid:X2})."
            };
        }

        return new SmuApplyResult
        {
            Success = false,
            Message = $"Errore applicazione All-Core OC: {resp ?? "nessuna risposta da SmuHost"}"
        };
    }

    /// <summary>
    /// Reverts CPU back to safe Precision Boost Overdrive / Auto mode and zeroed CO margins.
    /// </summary>
    public SmuApplyResult RevertToSafeStock()
    {
        if (!LiveSmuWriteReady)
        {
            return new SmuApplyResult
            {
                Success = true,
                SimulatedOnly = true,
                Message = "Profilo ripristinato ai valori Stock/Sicuri."
            };
        }

        var env = _topology.SafetyEnvelope;
        string? resp = SendCommand($"RESET|{env.DefaultPptW}|{env.DefaultTdcA}|{env.DefaultEdcA}");
        if (resp == "OK")
        {
            return new SmuApplyResult
            {
                Success = true,
                SimulatedOnly = false,
                Message = "SMU ripristinato LIVE in sicurezza a Stock / PBO Auto (CO = 0)."
            };
        }

        return new SmuApplyResult
        {
            Success = false,
            Message = $"Errore ripristino Stock SMU: {resp ?? "nessuna risposta da SmuHost"}"
        };
    }

    public static uint VoltsToSvi2Vid(double volts)
    {
        double clamped = Math.Clamp(volts, 0.800, 1.350);
        int vid = (int)Math.Round((1.550 - clamped) / 0.00625);
        return (uint)Math.Clamp(vid, 0x20, 0x78);
    }

    private void TryStartHostLocked(string hostExe, string zenDllPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = hostExe,
                Arguments = $"\"{zenDllPath}\"",
                WorkingDirectory = Path.GetDirectoryName(zenDllPath) ?? AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            var proc = new Process { StartInfo = psi };
            if (!proc.Start())
            {
                _lastInitDiagnostic = "Impossibile avviare RyzenTuner.SmuHost.exe.";
                return;
            }

            var readTask = proc.StandardOutput.ReadLineAsync();
            if (!readTask.Wait(TimeSpan.FromSeconds(6)))
            {
                _lastInitDiagnostic = "Timeout avvio RyzenTuner.SmuHost.exe.";
                try { proc.Kill(); } catch { }
                proc.Dispose();
                return;
            }

            string? readyLine = readTask.Result;
            if (!string.IsNullOrEmpty(readyLine) && readyLine.StartsWith("READY|OK", StringComparison.Ordinal))
            {
                _hostProcess = proc;
                ZenStatesCoreLoaded = true;
                return;
            }

            string errDetail = !string.IsNullOrEmpty(readyLine)
                ? readyLine.Replace("READY|ERR|", "")
                : proc.StandardError.ReadToEnd().Trim();

            _lastInitDiagnostic = string.IsNullOrWhiteSpace(errDetail) ? "Inizializzazione SMU rifiutata" : errDetail;
            try { if (!proc.HasExited) proc.Kill(); } catch { }
            proc.Dispose();
        }
        catch (Exception ex)
        {
            ZenStatesCoreLoaded = false;
            _lastInitDiagnostic = ex.GetBaseException().Message;
        }
    }

    private string? SendCommand(string line)
    {
        lock (_ipcLock)
        {
            if (_hostProcess == null || _hostProcess.HasExited)
            {
                return null;
            }

            try
            {
                _hostProcess.StandardInput.WriteLine(line);
                _hostProcess.StandardInput.Flush();

                var readTask = _hostProcess.StandardOutput.ReadLineAsync();
                if (readTask.Wait(TimeSpan.FromSeconds(4)))
                {
                    return readTask.Result;
                }
                return "ERR|Timeout comando SMU";
            }
            catch (Exception ex)
            {
                return $"ERR|{ex.GetBaseException().Message}";
            }
        }
    }

    private void DisposeHostProcessLocked()
    {
        if (_hostProcess != null)
        {
            try
            {
                if (!_hostProcess.HasExited)
                {
                    _hostProcess.StandardInput.WriteLine("QUIT");
                    _hostProcess.StandardInput.Flush();
                    if (!_hostProcess.WaitForExit(800))
                    {
                        _hostProcess.Kill();
                    }
                }
            }
            catch
            {
                try { if (!_hostProcess.HasExited) _hostProcess.Kill(); } catch { }
            }
            finally
            {
                _hostProcess.Dispose();
                _hostProcess = null;
            }
        }
        ZenStatesCoreLoaded = false;
    }

    private string FindFile(string fileName)
    {
        string inModules = Path.Combine(ModulesDirectory, fileName);
        if (File.Exists(inModules)) return inModules;

        string inBase = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(inBase)) return inBase;

        string inProgramFiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", fileName);
        if (File.Exists(inProgramFiles)) return inProgramFiles;

        return string.Empty;
    }

    private static bool CheckPawnIoInstalled()
    {
        string pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO");
        if (Directory.Exists(pf)) return true;

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
            return key != null;
        }
        catch
        {
            return false;
        }
    }

    private static bool CheckIsAdministrator()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(id);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private static double? ParseDouble(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : null;
    }

    public void Dispose()
    {
        lock (_ipcLock)
        {
            DisposeHostProcessLocked();
            LiveSmuWriteReady = false;
        }
    }
}
