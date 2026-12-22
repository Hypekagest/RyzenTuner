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
    public bool VcoreIsActual { get; init; } = true;
    public bool IsCachedFallback { get; init; }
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
    private LiveHardwareSensors? _lastGoodSensors;
    private int _consecutiveSensorMisses;
    private bool _pipeDesynced;
    private DateTime _lastAutoRestartUtc = DateTime.MinValue;

    public int TotalSensorTimeouts { get; private set; }
    public int TotalPipeRecoveries { get; private set; }
    public string LastIpcDiagnostic { get; private set; } = string.Empty;
    public string LastCommandSent { get; private set; } = string.Empty;
    public event Action<string, string>? DiagnosticLogged;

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
            _pipeDesynced = false;
            _consecutiveSensorMisses = 0;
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
            bool needsRecovery = false;
            lock (_ipcLock)
            {
                if (_pipeDesynced || _hostProcess == null || _hostProcess.HasExited)
                {
                    if ((DateTime.UtcNow - _lastAutoRestartUtc).TotalSeconds >= 10.0)
                    {
                        _lastAutoRestartUtc = DateTime.UtcNow;
                        TryRecoverHostLocked("polling");
                    }
                    else
                    {
                        needsRecovery = true;
                    }
                }
            }
            if (needsRecovery)
            {
                return ReturnCachedOrEmpty();
            }

            string? resp = SendCommand("SENSORS", isWriteOrCritical: false);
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
                bool vcoreIsActual = parts.Length <= 12 || parts[12] != "0";

                if (temp.HasValue || vcore.HasValue || ppt.HasValue)
                {
                    _consecutiveSensorMisses = 0;
                    var fresh = new LiveHardwareSensors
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
                        VcoreIsActual = vcoreIsActual,
                        IsCachedFallback = false,
                        SourceLabel = vcoreIsActual ? "SMU Live (PawnIO)" : "SMU Live (VID Req)"
                    };
                    _lastGoodSensors = fresh;
                    return fresh;
                }
            }
            else if (resp == null && !_pipeDesynced)
            {
                // SmuHost exited unexpectedly -> schedule clean restart
                _pipeDesynced = true;
                LastIpcDiagnostic = "SmuHost terminato in modo imprevisto";
                DiagnosticLogged?.Invoke("SMU_EXIT", LastIpcDiagnostic);
            }

            return ReturnCachedOrEmpty();
        }

        return new LiveHardwareSensors
        {
            IsLiveSmuData = false,
            SourceLabel = PawnIoDriverInstalled ? "SMU in attesa" : "Native Windows (Zero-WinRing0)"
        };
    }

    private LiveHardwareSensors ReturnCachedOrEmpty()
    {
        _consecutiveSensorMisses++;
        // Hold the last valid sample for up to 5 transient ticks to eliminate UI flapping!
        if (_lastGoodSensors != null && _consecutiveSensorMisses <= 5)
        {
            return new LiveHardwareSensors
            {
                IsLiveSmuData = true,
                TctlTempC = _lastGoodSensors.TctlTempC,
                VcoreVolts = _lastGoodSensors.VcoreVolts,
                RequestedVidVolts = _lastGoodSensors.RequestedVidVolts,
                PackagePowerWatts = _lastGoodSensors.PackagePowerWatts,
                TdcAmps = _lastGoodSensors.TdcAmps,
                EdcAmps = _lastGoodSensors.EdcAmps,
                VsocVolts = _lastGoodSensors.VsocVolts,
                FclkMHz = _lastGoodSensors.FclkMHz,
                UclkMHz = _lastGoodSensors.UclkMHz,
                MclkMHz = _lastGoodSensors.MclkMHz,
                VrmTempC = _lastGoodSensors.VrmTempC,
                VcoreIsActual = _lastGoodSensors.VcoreIsActual,
                IsCachedFallback = true,
                SourceLabel = "SMU Live (cache)"
            };
        }

        return new LiveHardwareSensors
        {
            IsLiveSmuData = false,
            SourceLabel = "SMU in recupero"
        };
    }

    public string ReadRawSmuDiagnostics()
    {
        if (!LiveSmuWriteReady || _pipeDesynced)
        {
            return $"SMU_OFFLINE|Admin={IsRunningAsAdmin}|PawnIO={PawnIoDriverInstalled}|ZenLoaded={ZenStatesCoreLoaded}|Desync={_pipeDesynced}|LastErr={_lastInitDiagnostic}";
        }

        string? resp = SendCommand("DIAG_RAW", isWriteOrCritical: false);
        return string.IsNullOrEmpty(resp) ? "DIAG_RAW_EMPTY" : resp;
    }

    public string ReadMcaHardwareErrors()
    {
        if (!LiveSmuWriteReady || _pipeDesynced) return "NONE";
        string? resp = SendCommand("MCA_CHECK", isWriteOrCritical: false);
        if (!string.IsNullOrEmpty(resp) && resp.StartsWith("OK|", StringComparison.Ordinal))
        {
            return resp.Substring(3);
        }
        return "NONE";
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

        string cmd = $"PBO|{safePpt}|{safeTdc}|{safeEdc}|{safeThm}|{safeScalar}|{safeFmax}";
        string? resp = SendCommand(cmd, isWriteOrCritical: true);
        DiagnosticLogged?.Invoke("SMU_WRITE", $"{cmd} => {resp ?? "null"}");
        if (!string.IsNullOrEmpty(resp) && resp.StartsWith("OK|", StringComparison.Ordinal))
        {
            string[] parts = resp.Split('|');
            bool okPpt = parts.Length > 1 && parts[1] == "1";
            bool okTdc = parts.Length > 2 && parts[2] == "1";
            bool okEdc = parts.Length > 3 && parts[3] == "1";
            bool okThm = parts.Length > 4 && parts[4] == "1";
            bool okScalar = parts.Length > 5 && parts[5] == "1";
            bool okFmax = parts.Length > 6 && parts[6] == "1";
            bool ocExited = parts.Length <= 7 || parts[7] == "1";

            string extras = string.Empty;
            if (okThm) extras += $", THM={safeThm}°C";
            if (okScalar) extras += $", Scalar={safeScalar}x";
            if (okFmax) extras += $", FMax={safeFmax}MHz";
            string ocNote = ocExited
                ? " • Boost dinamico PBO2 attivo (Manual OC disattivato)"
                : " • ⚠ ATTENZIONE: l'SMU riporta ancora Manual OC attivo (se il clock resta fisso, imposta CPU Ratio su Auto nel BIOS o fai un riavvio a freddo!)";

            if (!ocExited)
            {
                DiagnosticLogged?.Invoke("SMU_WRITE", "PBO: DisableOcMode left GetOcMode()=true (latched by BIOS/AGESA)");
            }

            return new SmuApplyResult
            {
                Success = okPpt || okTdc || okEdc || okThm || okScalar || okFmax,
                SimulatedOnly = false,
                Message = $"SMU Live PBO2 applicato: PPT={safePpt}W ({(okPpt ? "OK" : "N/A")}), TDC={safeTdc}A ({(okTdc ? "OK" : "N/A")}), EDC={safeEdc}A ({(okEdc ? "OK" : "N/A")}){extras}{ocNote}."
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
        int verifiedReadback = 0;
        var readbackSummary = new List<string>();
        foreach (var kv in offsets.OrderBy(k => k.Key))
        {
            int safeCo = env.ClampCo(kv.Value);
            var (ccd, coreInCcd, logicalCore) = ResolveCoreAddressing(kv.Key);

            string? resp = SendCommand($"CO|{coreInCcd}|{ccd}|{safeCo}|{logicalCore}", isWriteOrCritical: true);
            if (!string.IsNullOrEmpty(resp) && (resp == "OK" || resp.StartsWith("OK|", StringComparison.Ordinal)))
            {
                applied++;
                if (resp.StartsWith("OK|", StringComparison.Ordinal) &&
                    int.TryParse(resp.Substring(3), NumberStyles.Integer, CultureInfo.InvariantCulture, out int hwCo))
                {
                    if (hwCo == safeCo) verifiedReadback++;
                    readbackSummary.Add($"C{kv.Key}:{hwCo:+#;-#;0}");
                }
            }
            else
            {
                DiagnosticLogged?.Invoke("SMU_WRITE", $"CO|{coreInCcd}|{ccd}|{safeCo}|{logicalCore} => {resp ?? "null"}");
            }
        }

        string verifyNote = verifiedReadback > 0
            ? $" (VERIFICATO HW {verifiedReadback}/{offsets.Count}: {string.Join(" ", readbackSummary.Take(8))})"
            : string.Empty;
        DiagnosticLogged?.Invoke("SMU_WRITE", $"CO batch: {applied}/{offsets.Count} applied, {verifiedReadback} hw-verified");

        return new SmuApplyResult
        {
            Success = applied > 0,
            SimulatedOnly = false,
            Message = $"Curve Optimizer applicato LIVE su {applied}/{offsets.Count} core via SMU{verifyNote}."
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

        int mv = (int)Math.Round(safeVolt * 1000.0);
        uint vidPreview = VoltsToVid(safeVolt, IsSvi3Generation);
        string cmd = $"OC_MV|{safeFreq}|{mv}";
        string? resp = SendCommand(cmd, isWriteOrCritical: true);
        DiagnosticLogged?.Invoke("SMU_WRITE", $"{cmd} ({safeVolt:F3}V, {(IsSvi3Generation ? "SVI3" : "SVI2")} 0x{vidPreview:X2}) => {resp ?? "null"}");
        if (!string.IsNullOrEmpty(resp) && (resp == "OK" || resp.StartsWith("OK|", StringComparison.Ordinal)))
        {
            string vidLabel = resp.StartsWith("OK|", StringComparison.Ordinal) ? resp.Substring(3) : $"0x{vidPreview:X2}";
            return new SmuApplyResult
            {
                Success = true,
                SimulatedOnly = false,
                Message = $"All-Core OC applicato LIVE: {safeFreq} MHz @ {safeVolt:F3}V ({(IsSvi3Generation ? "SVI3" : "SVI2")} VID {vidLabel})."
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
        string cmd = $"RESET|{env.DefaultPptW}|{env.DefaultTdcA}|{env.DefaultEdcA}";
        string? resp = SendCommand(cmd, isWriteOrCritical: true);
        DiagnosticLogged?.Invoke("SMU_WRITE", $"{cmd} => {resp ?? "null"}");
        if (resp == "OK" || resp == "OK|OC_LATCHED")
        {
            bool latched = resp == "OK|OC_LATCHED";
            return new SmuApplyResult
            {
                Success = true,
                SimulatedOnly = false,
                Message = latched
                    ? "SMU ripristinato a Stock/CO=0, ma Manual OC risulta ancora bloccato dal BIOS/AGESA (riavvia a freddo o imposta CPU Ratio su Auto nel BIOS)."
                    : "SMU ripristinato LIVE in sicurezza a Stock / PBO Auto (Manual OC disattivato, CO = 0)."
            };
        }

        return new SmuApplyResult
        {
            Success = false,
            Message = $"Errore ripristino Stock SMU: {resp ?? "nessuna risposta da SmuHost"}"
        };
    }

    // =========================================================================
    // v5.0.0 — ENTHUSIAST LAB LIVE SMU READERS & SAFETY-CLAMPED WRITERS
    // =========================================================================

    /// <summary>
    /// Reads live BIOS/SMU state: active per-core Curve Optimizer margins, FMax, PBO Scalar,
    /// fused factory limits, OC mode, and PROCHOT status.
    /// </summary>
    public BiosSmuSyncSnapshot ReadBiosSmuSync()
    {
        if (!LiveSmuWriteReady)
        {
            return new BiosSmuSyncSnapshot
            {
                IsLiveData = false,
                Summary = "SMU Live non connesso: impossibile leggere i registri BIOS/SMU in tempo reale."
            };
        }

        string logicalCsv = string.Join(",", Enumerable.Range(0, _topology.PhysicalCores).Select(i => ResolveCoreAddressing(i).LogicalCore));
        string? resp = SendCommand($"BIOS_SYNC|{_topology.PhysicalCores}|{logicalCsv}", isWriteOrCritical: false);
        if (string.IsNullOrEmpty(resp) || !resp.StartsWith("OK|", StringComparison.Ordinal))
        {
            return new BiosSmuSyncSnapshot
            {
                IsLiveData = false,
                Summary = $"Lettura BIOS/SMU non disponibile ({resp ?? "timeout"})."
            };
        }

        string[] p = resp.Split('|');
        int? fmax = p.Length > 1 && int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int fm) && fm > 1000 ? fm : null;
        double? scalar = p.Length > 2 ? ParseDouble(p[2]) : null;
        int? fusedPpt = p.Length > 3 && int.TryParse(p[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int fp) && fp > 0 ? fp : null;
        int? fusedTdc = p.Length > 4 && int.TryParse(p[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ft) && ft > 0 ? ft : null;
        int? fusedEdc = p.Length > 5 && int.TryParse(p[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out int fe) && fe > 0 ? fe : null;
        bool ocMode = p.Length > 6 && p[6] == "1";
        bool? prochot = p.Length > 7 && (p[7] == "0" || p[7] == "1") ? p[7] == "1" : null;

        var coMap = new Dictionary<int, int>();
        if (p.Length > 8 && !string.IsNullOrWhiteSpace(p[8]))
        {
            foreach (string pair in p[8].Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] kv = pair.Split(':');
                if (kv.Length == 2 &&
                    int.TryParse(kv[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cIdx) &&
                    int.TryParse(kv[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int coVal))
                {
                    coMap[cIdx] = coVal;
                }
            }
        }

        string coText = coMap.Count > 0
            ? string.Join(" ", coMap.OrderBy(k => k.Key).Select(k => $"C{k.Key}:{(k.Value > 0 ? "+" : "")}{k.Value}"))
            : "non leggibile da BIOS/SMU";

        string summary = $"SMU Live Sync • FMax {(fmax.HasValue ? $"{fmax} MHz" : "Auto")} • Scalar {(scalar.HasValue ? $"{scalar:F1}x" : "1x")} • " +
                         $"OC Mode {(ocMode ? "MANUALE" : "PBO/Auto")} • PROCHOT {(prochot.HasValue ? (prochot.Value ? "ON" : "OFF") : "N/D")} | CO Live: {coText}";

        return new BiosSmuSyncSnapshot
        {
            IsLiveData = true,
            LivePerCoreCo = coMap,
            FMaxMHz = fmax,
            PboScalar = scalar,
            FusedPptW = fusedPpt,
            FusedTdcA = fusedTdc,
            FusedEdcA = fusedEdc,
            IsManualOcActive = ocMode,
            IsProchotEnabled = prochot,
            Summary = summary
        };
    }

    /// <summary>
    /// Reads factory CPPC preferred core scores, per-core live HW VID & clock, and per-CCD hotspot temps.
    /// </summary>
    public CppcCcdTelemetrySnapshot ReadCppcAndCcdSnapshot()
    {
        if (!LiveSmuWriteReady)
        {
            return new CppcCcdTelemetrySnapshot { IsLiveData = false };
        }

        string? resp = SendCommand($"CPPC_CCD|{_topology.PhysicalCores}", isWriteOrCritical: false);
        if (string.IsNullOrEmpty(resp) || !resp.StartsWith("OK|", StringComparison.Ordinal))
        {
            return new CppcCcdTelemetrySnapshot { IsLiveData = false };
        }

        string[] p = resp.Split('|');
        double? ccd0 = p.Length > 1 ? ParseDouble(p[1]) : null;
        double? ccd1 = p.Length > 2 ? ParseDouble(p[2]) : null;
        var cppcMap = new Dictionary<int, int>();
        var vidMap = new Dictionary<int, double>();
        var mhzMap = new Dictionary<int, double>();

        if (p.Length > 3 && !string.IsNullOrWhiteSpace(p[3]))
        {
            foreach (string entry in p[3].Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] f = entry.Split(':');
                if (f.Length >= 4 && int.TryParse(f[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int coreIdx))
                {
                    if (int.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int sc) && sc > 0)
                        cppcMap[coreIdx] = sc;
                    double? v = ParseDouble(f[2]);
                    if (v.HasValue && v.Value > 0.5)
                        vidMap[coreIdx] = v.Value;
                    double? mhz = ParseDouble(f[3]);
                    if (mhz.HasValue && mhz.Value > 400)
                        mhzMap[coreIdx] = mhz.Value;
                }
            }
        }

        return new CppcCcdTelemetrySnapshot
        {
            IsLiveData = cppcMap.Count > 0 || vidMap.Count > 0 || ccd0.HasValue,
            PerCoreCppcScore = cppcMap,
            PerCoreVidVolts = vidMap,
            PerCoreHwClockMHz = mhzMap,
            Ccd0TempC = ccd0,
            Ccd1TempC = ccd1
        };
    }

    /// <summary>
    /// Reads live DRAM primary/secondary timings and EXPO/XMP status directly from the IMC via PawnIO.
    /// </summary>
    public MemoryTimingsSnapshot ReadMemoryTimingsRaw(LiveHardwareSensors? latestSensors = null)
    {
        if (!LiveSmuWriteReady)
        {
            return new MemoryTimingsSnapshot
            {
                IsLiveData = false,
                FclkMHz = latestSensors?.FclkMHz,
                UclkMHz = latestSensors?.UclkMHz,
                MclkMHz = latestSensors?.MclkMHz
            };
        }

        string? resp = SendCommand("MEM_INFO", isWriteOrCritical: false);
        if (string.IsNullOrEmpty(resp) || !resp.StartsWith("OK|", StringComparison.Ordinal))
        {
            return new MemoryTimingsSnapshot
            {
                IsLiveData = false,
                FclkMHz = latestSensors?.FclkMHz,
                UclkMHz = latestSensors?.UclkMHz,
                MclkMHz = latestSensors?.MclkMHz
            };
        }

        string[] p = resp.Split('|');
        string memType = p.Length > 1 && !string.IsNullOrWhiteSpace(p[1]) ? p[1] : (_topology.Generation >= RyzenGeneration.Zen4Raphael ? "DDR5" : "DDR4");
        string cap = p.Length > 2 && !string.IsNullOrWhiteSpace(p[2]) ? p[2] : "-";
        bool? expo = p.Length > 3 && (p[3] == "0" || p[3] == "1") ? p[3] == "1" : null;
        double freq = p.Length > 4 ? (ParseDouble(p[4]) ?? 0) : 0;
        int cl = ParseInt(p, 5);
        int rcdrd = ParseInt(p, 6);
        int rcdwr = ParseInt(p, 7);
        int rp = ParseInt(p, 8);
        int ras = ParseInt(p, 9);
        int rc = ParseInt(p, 10);
        int rfc = ParseInt(p, 11);
        double rfcNs = p.Length > 12 ? (ParseDouble(p[12]) ?? 0) : 0;
        int rrds = ParseInt(p, 13);
        int rrdl = ParseInt(p, 14);
        int faw = ParseInt(p, 15);
        int refi = ParseInt(p, 16);
        bool gdm = p.Length > 17 && p[17] == "1";
        string cmd2t = p.Length > 18 && !string.IsNullOrWhiteSpace(p[18]) ? p[18] : (gdm ? "1T (GDM)" : "1T");

        double? mclk = latestSensors?.MclkMHz ?? (freq > 400 ? freq : null);
        if (freq <= 100 && mclk.HasValue) freq = mclk.Value;

        return MemoryTimingsAnalyzer.Analyze(
            isLive: cl > 0 || freq > 400,
            memoryType: memType,
            totalCapacity: cap,
            isExpoActive: expo,
            dramFreqMHz: freq,
            tcl: cl,
            trcdrd: rcdrd,
            trcdwr: rcdwr,
            trp: rp,
            tras: ras,
            trc: rc,
            trfc: rfc,
            trfcNs: rfcNs,
            trrds: rrds,
            trrdl: rrdl,
            tfaw: faw,
            trefi: refi,
            gdm: gdm,
            cmdRate: cmd2t,
            fclkMHz: latestSensors?.FclkMHz,
            uclkMHz: latestSensors?.UclkMHz,
            mclkMHz: mclk,
            generation: _topology.Generation);
    }

    /// <summary>
    /// Reads physical RAM sticks &amp; DRAM IC die from PawnIO SMBus SPD EEPROM (Samsung B-Die,
    /// SK Hynix CJR/DJR/A-Die/M-Die, Micron Rev.E/B) with zero-WinRing0 SMBIOS Type 17 fallback.
    /// </summary>
    public DramStickIdentity ReadDramStickIdentity(MemoryTimingsSnapshot? currentTimings = null)
    {
        bool isDdr5 = _topology.Generation >= RyzenGeneration.Zen4Raphael;
        int liveTcl = currentTimings?.Tcl ?? 0;
        double liveTrfcNs = currentTimings?.TrfcNs ?? 0;

        if (LiveSmuWriteReady)
        {
            string? resp = SendCommand("MEM_SPD", isWriteOrCritical: false);
            if (!string.IsNullOrEmpty(resp) && resp.StartsWith("OK|", StringComparison.Ordinal))
            {
                string[] p = resp.Split('|');
                int sticks = ParseInt(p, 1);
                string modMfg = p.Length > 2 ? p[2] : string.Empty;
                string pn = p.Length > 3 ? p[3] : string.Empty;
                string dramMfg = p.Length > 4 ? p[4] : string.Empty;
                int density = ParseInt(p, 5);
                int stepping = ParseInt(p, 6);
                int ranks = ParseInt(p, 7);
                bool hasXmp = p.Length > 8 && p[8] == "1";
                bool hasExpo = p.Length > 9 && p[9] == "1";

                if (sticks > 0 || !string.IsNullOrWhiteSpace(dramMfg) || !string.IsNullOrWhiteSpace(pn))
                {
                    return DramStickDetector.ClassifyFromMetadata(
                        isDdr5: isDdr5,
                        source: !string.IsNullOrWhiteSpace(dramMfg) ? "SPD EEPROM (PawnIO)" : "SPD / APOB (PawnIO)",
                        stickCount: Math.Max(1, sticks),
                        moduleManufacturer: modMfg,
                        partNumber: pn,
                        dramChipManufacturer: dramMfg,
                        dieDensityMbit: density,
                        dramStepping: stepping,
                        ranks: ranks,
                        hasXmp: hasXmp,
                        hasExpo: hasExpo,
                        liveTcl: liveTcl,
                        liveTrfcNs: liveTrfcNs);
                }
            }
        }

        // Fallback: Windows SMBIOS Type 17 table (works even without PawnIO / admin!)
        return DramStickDetector.DetectFromSmbiosFallback(isDdr5, liveTcl, liveTrfcNs);
    }

    /// <summary>
    /// Reads Zen 5 15-point Curve Shaper margins from SMU (5 frequency bands x 3 temperature tiers).
    /// </summary>
    public int[]? ReadCurveShaperMargins()
    {
        if (!LiveSmuWriteReady || !_topology.SafetyEnvelope.SupportsCurveShaper) return null;
        string? resp = SendCommand("CURVE_SHAPER_GET", isWriteOrCritical: false);
        if (string.IsNullOrEmpty(resp) || !resp.StartsWith("OK|", StringComparison.Ordinal)) return null;
        string payload = resp.Substring(3);
        var values = new List<int>();
        foreach (string tok in payload.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(tok, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            {
                values.Add(Math.Clamp(v, -30, 30));
            }
        }
        return values.Count > 0 ? values.ToArray() : null;
    }

    /// <summary>
    /// Applies Zen 5 15-point Curve Shaper matrix safely via SMU (strictly Zen 5 & clamped -30..+30).
    /// </summary>
    public SmuApplyResult ApplyCurveShaperMatrix(IReadOnlyList<CurveShaperBandRow> bands)
    {
        var env = _topology.SafetyEnvelope;
        if (!env.SupportsCurveShaper)
        {
            return new SmuApplyResult
            {
                Success = false,
                SimulatedOnly = true,
                Message = $"Curve Shaper 15-punti è supportato nativamente solo su AMD Ryzen 9000 (Zen 5). CPU rilevata: {env.Codename}."
            };
        }

        if (!LiveSmuWriteReady)
        {
            return new SmuApplyResult
            {
                Success = true,
                SimulatedOnly = true,
                Message = $"Matrice Curve Shaper 15-punti validata ({bands.Count} bande × 3 temp, range sicuro -30..+30). Attiva PawnIO per applicarla live."
            };
        }

        int applied = 0;
        foreach (var b in bands)
        {
            int low = Math.Clamp(b.LowTempMargin, -30, 30);
            int med = Math.Clamp(b.MedTempMargin, -30, 30);
            int high = Math.Clamp(b.HighTempMargin, -30, 30);
            string? resp = SendCommand($"CURVE_SHAPER_SET|{b.FrequencyTierIndex}|{high}|{med}|{low}");
            if (resp == "OK") applied++;
        }

        return new SmuApplyResult
        {
            Success = applied > 0,
            SimulatedOnly = false,
            Message = applied > 0
                ? $"Zen 5 Curve Shaper LIVE applicato su {applied}/{bands.Count} bande di frequenza via SMU."
                : "SMU ha rifiutato i comandi Curve Shaper (verifica AGESA/BIOS aggiornato)."
        };
    }

    /// <summary>
    /// Applies asymmetric per-CCD frequency OC (ideal for dual-CCD Ryzen 9 CPUs), strictly clamped.
    /// </summary>
    public SmuApplyResult ApplyAsymmetricCcdOc(int ccdIndex, int freqMHz, double voltageV)
    {
        var env = _topology.SafetyEnvelope;
        if (!env.SupportsManualAllCoreOc)
        {
            return new SmuApplyResult { Success = false, SimulatedOnly = true, Message = env.X3DProtectionNote };
        }

        int safeCcd = Math.Clamp(ccdIndex, 0, Math.Max(0, _topology.CcdCount - 1));
        int safeFreq = env.ClampFrequencyMHz(freqMHz);
        double safeVolt = env.ClampVoltage(voltageV);

        if (!LiveSmuWriteReady)
        {
            return new SmuApplyResult
            {
                Success = true,
                SimulatedOnly = true,
                Message = $"OC Asimmetrico CCD{safeCcd} validato: {safeFreq} MHz @ {safeVolt:F3}V (entro limite sicuro {env.HardMaxVoltageV:F3}V)."
            };
        }

        int mv = (int)Math.Round(safeVolt * 1000.0);
        string? resp = SendCommand($"OC_CCD_MV|{safeCcd}|{safeFreq}|{mv}", isWriteOrCritical: true);
        return resp == "OK"
            ? new SmuApplyResult { Success = true, SimulatedOnly = false, Message = $"OC Asimmetrico LIVE applicato su CCD{safeCcd}: {safeFreq} MHz @ {safeVolt:F3}V." }
            : new SmuApplyResult { Success = false, Message = $"Errore OC CCD{safeCcd}: {resp ?? "timeout"}" };
    }

    /// <summary>
    /// Applies single physical core frequency OC via SMU, strictly clamped within RyzenSafetyEnvelope.
    /// </summary>
    public SmuApplyResult ApplySingleCoreOc(int physicalCoreIndex, int freqMHz, double voltageV)
    {
        var env = _topology.SafetyEnvelope;
        if (!env.SupportsManualAllCoreOc)
        {
            return new SmuApplyResult { Success = false, SimulatedOnly = true, Message = env.X3DProtectionNote };
        }

        int safeFreq = env.ClampFrequencyMHz(freqMHz);
        double safeVolt = env.ClampVoltage(voltageV);
        var (ccd, coreInCcd, logicalCore) = ResolveCoreAddressing(physicalCoreIndex);

        if (!LiveSmuWriteReady)
        {
            return new SmuApplyResult
            {
                Success = true,
                SimulatedOnly = true,
                Message = $"OC Per-Core validato su Core #{physicalCoreIndex}: {safeFreq} MHz @ {safeVolt:F3}V."
            };
        }

        int mv = (int)Math.Round(safeVolt * 1000.0);
        string? resp = SendCommand($"OC_CORE_MV|{logicalCore}|{coreInCcd}|{ccd}|{safeFreq}|{mv}", isWriteOrCritical: true);
        return resp == "OK"
            ? new SmuApplyResult { Success = true, SimulatedOnly = false, Message = $"OC Per-Core LIVE applicato su Core #{physicalCoreIndex} (CCD{ccd}): {safeFreq} MHz @ {safeVolt:F3}V." }
            : new SmuApplyResult { Success = false, Message = $"Errore OC Core #{physicalCoreIndex}: {resp ?? "timeout"}" };
    }

    /// <summary>
    /// Reads live iGPU Curve Optimizer margin (for Ryzen 7000/8000G/9000 with integrated Radeon graphics).
    /// </summary>
    public int? ReadIgpuCurveOptimizer()
    {
        if (!LiveSmuWriteReady) return null;
        string? resp = SendCommand("IGPU_GET", isWriteOrCritical: false);
        if (!string.IsNullOrEmpty(resp) && resp.StartsWith("OK|", StringComparison.Ordinal) &&
            int.TryParse(resp.Substring(3), NumberStyles.Integer, CultureInfo.InvariantCulture, out int margin))
        {
            return Math.Clamp(margin, -30, 30);
        }
        return null;
    }

    /// <summary>
    /// Safely tunes integrated Radeon iGPU Curve Optimizer (-30..+15) and optional GFX clock overdrive.
    /// </summary>
    public SmuApplyResult ApplySafeIgpuTuning(int coMargin, int gfxFreqMHz = 0, double gfxVoltageV = 1.120)
    {
        var env = _topology.SafetyEnvelope;
        int safeCo = Math.Clamp(coMargin, -30, 0);
        // Never allow manual GFX clock/voltage overdrive on locked X3D CPUs (7000X3D) or Unknown CPUs
        bool allowGfxOverdrive = env.SupportsManualAllCoreOc && !env.IsX3D;
        int safeFreq = (allowGfxOverdrive && gfxFreqMHz > 0) ? Math.Clamp(gfxFreqMHz, 600, 2800) : 0;
        double safeVolt = Math.Clamp(gfxVoltageV, 0.850, 1.180);
        int mv = safeFreq > 0 ? (int)Math.Round(safeVolt * 1000.0) : 0;

        if (!LiveSmuWriteReady)
        {
            return new SmuApplyResult
            {
                Success = true,
                SimulatedOnly = true,
                Message = $"Tuning iGPU validato: GPU CO {safeCo:+0;-0;0}{(safeFreq > 0 ? $", GFX {safeFreq} MHz @ {safeVolt:F3}V" : "")}."
            };
        }

        string? resp = SendCommand($"IGPU_SET_MV|{safeCo}|{safeFreq}|{mv}", isWriteOrCritical: true);
        if (!string.IsNullOrEmpty(resp) && resp.StartsWith("OK|", StringComparison.Ordinal))
        {
            string[] p = resp.Split('|');
            bool okCo = p.Length > 1 && p[1] == "1";
            bool okGfx = p.Length > 2 && p[2] == "1";
            return new SmuApplyResult
            {
                Success = okCo || okGfx,
                SimulatedOnly = false,
                Message = $"Tuning iGPU LIVE applicato: GPU CO {safeCo:+0;-0;0} ({(okCo ? "OK" : "N/A")}){(safeFreq > 0 ? $", GFX {safeFreq} MHz ({(okGfx ? "OK" : "N/A")})" : "")}."
            };
        }

        return new SmuApplyResult
        {
            Success = false,
            Message = $"iGPU Tuning non applicato: {resp ?? "CPU senza iGPU integrata o comando non supportato"}"
        };
    }

    private static int ParseInt(string[] parts, int idx)
    {
        return parts.Length > idx && int.TryParse(parts[idx], NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;
    }

    public bool IsSvi3Generation => _topology.Generation >= RyzenGeneration.Zen4Raphael;

    public (uint Ccd, uint CoreInCcd, int LogicalCore) ResolveCoreAddressing(int physicalCoreIndex)
    {
        var mapping = _topology.CoreMappings.FirstOrDefault(m => m.PhysicalCoreIndex == physicalCoreIndex);
        int ccd = mapping?.CcdIndex ?? (physicalCoreIndex / 8);
        var sameCcdCores = _topology.CoreMappings
            .Where(m => m.CcdIndex == ccd)
            .OrderBy(m => m.PhysicalCoreIndex)
            .ToList();
        int idxInCcd = sameCcdCores.FindIndex(m => m.PhysicalCoreIndex == physicalCoreIndex);
        if (idxInCcd < 0) idxInCcd = physicalCoreIndex % 8;
        // ZenStates-Core MakeCoreMaskForLogicalCore(int) indexes ApobCoreMap.Cores[0..PhysicalCores-1] (enabled physical core index, NOT OS SMT thread ID!)
        int activeCoreIndex = Math.Max(0, physicalCoreIndex);
        return ((uint)Math.Max(0, ccd), (uint)Math.Max(0, idxInCcd), activeCoreIndex);
    }

    public static uint VoltsToSvi2Vid(double volts)
    {
        double clamped = Math.Clamp(volts, 0.800, 1.350);
        int vid = (int)Math.Round((1.550 - clamped) / 0.00625);
        return (uint)Math.Clamp(vid, 0x20, 0x78);
    }

    public static uint VoltsToSvi3Vid(double volts)
    {
        double clamped = Math.Clamp(volts, 0.800, 1.350);
        int vid = (int)Math.Round((clamped - 0.245) / 0.005);
        return (uint)Math.Clamp(vid, 0x6F, 0xDD);
    }

    public static uint VoltsToVid(double volts, bool isSvi3) =>
        isSvi3 ? VoltsToSvi3Vid(volts) : VoltsToSvi2Vid(volts);

    private void TryStartHostLocked(string hostExe, string zenDllPath)
    {
        try
        {
            var env = _topology.SafetyEnvelope;
            string svi3Arg = IsSvi3Generation ? "SVI3=1" : "SVI3=0";
            string x3dArg = !env.SupportsManualAllCoreOc ? "X3D_LOCKED=1" : "X3D_LOCKED=0";
            int maxMv = Math.Clamp((int)Math.Round(env.HardMaxVoltageV * 1000.0), 900, 1275);
            var psi = new ProcessStartInfo
            {
                FileName = hostExe,
                Arguments = $"\"{zenDllPath}\" {svi3Arg} {x3dArg} MAX_MV={maxMv}",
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
                // Drain StandardError asynchronously so >4KB stderr output from SmuHost/ZenStates-Core can never deadlock the pipe!
                proc.ErrorDataReceived += (_, _) => { };
                try { proc.BeginErrorReadLine(); } catch { }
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

    private bool TryRecoverHostLocked(string reason)
    {
        DisposeHostProcessLocked();
        string zenDll = FindFile("ZenStates-Core.dll");
        string hostExe = Path.Combine(AppContext.BaseDirectory, "RyzenTuner.SmuHost.exe");
        if (!string.IsNullOrEmpty(zenDll) && File.Exists(hostExe))
        {
            TotalPipeRecoveries++;
            DiagnosticLogged?.Invoke("SMU_RECOVER", $"Riavvio pulito SmuHost ({reason}; prev={LastIpcDiagnostic}).");
            TryStartHostLocked(hostExe, zenDll);
        }
        _pipeDesynced = !ZenStatesCoreLoaded;
        return ZenStatesCoreLoaded && _hostProcess != null && !_hostProcess.HasExited;
    }

    private string? SendCommand(string line, bool isWriteOrCritical = true)
    {
        lock (_ipcLock)
        {
            // Critical/write commands (OC, PBO, CO, RESET, BIOS_SYNC, etc.) ALWAYS recover immediately if the pipe was desynced or exited!
            if (_pipeDesynced || _hostProcess == null || _hostProcess.HasExited)
            {
                if (!isWriteOrCritical || !LiveSmuWriteReady)
                {
                    return null;
                }
                if (!TryRecoverHostLocked("pre-write"))
                {
                    return $"ERR|SmuHost non disponibile ({_lastInitDiagnostic})";
                }
            }

            TimeSpan timeout = isWriteOrCritical ? TimeSpan.FromSeconds(6.0) : TimeSpan.FromSeconds(4.0);
            int maxAttempts = isWriteOrCritical ? 2 : 1;

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                if (_hostProcess == null || _hostProcess.HasExited)
                {
                    if (attempt < maxAttempts && TryRecoverHostLocked("exited-retry"))
                    {
                        continue;
                    }
                    _pipeDesynced = true;
                    return null;
                }

                try
                {
                    LastCommandSent = line.Length > 48 ? line[..48] : line;
                    _hostProcess.StandardInput.WriteLine(line);
                    _hostProcess.StandardInput.Flush();

                    var readTask = _hostProcess.StandardOutput.ReadLineAsync();
                    if (readTask.Wait(timeout))
                    {
                        string? result = readTask.Result;
                        if (result == null && attempt < maxAttempts)
                        {
                            // Process exited mid-command; recover cleanly and retry once
                            if (TryRecoverHostLocked("eof-retry")) continue;
                        }
                        return result;
                    }

                    // CRITICAL: Immediately kill & dispose the wedged SmuHost so its in-flight ReadLineAsync()
                    // can NEVER collide with a subsequent command (eliminates InvalidOperationException / stale pipe reads!).
                    string cmdTag = line.Split('|')[0];
                    LastIpcDiagnostic = $"Timeout {cmdTag} (>{timeout.TotalSeconds:F0}s)";
                    TotalSensorTimeouts++;
                    _pipeDesynced = true;
                    DiagnosticLogged?.Invoke("SMU_TIMEOUT", LastIpcDiagnostic);
                    DisposeHostProcessLocked();

                    if (attempt < maxAttempts && TryRecoverHostLocked("timeout-retry"))
                    {
                        continue;
                    }

                    return $"ERR|Timeout comando SMU ({cmdTag} >{timeout.TotalSeconds:F0}s)";
                }
                catch (Exception ex)
                {
                    LastIpcDiagnostic = ex.GetBaseException().Message;
                    _pipeDesynced = true;
                    DisposeHostProcessLocked();
                    if (attempt < maxAttempts && TryRecoverHostLocked("exception-retry"))
                    {
                        continue;
                    }
                    return $"ERR|{LastIpcDiagnostic}";
                }
            }

            return null;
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
