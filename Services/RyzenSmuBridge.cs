using System.IO;
using System.Reflection;
using System.Security.Principal;
using Microsoft.Win32;
using RyzenTuner.Models;

namespace RyzenTuner.Services;

public sealed class LiveHardwareSensors
{
    public bool IsLiveSmuData { get; init; }
    public double? TctlTempC { get; init; }
    public double? VcoreVolts { get; init; }
    public double? PackagePowerWatts { get; init; }
    public double? TdcAmps { get; init; }
    public double? EdcAmps { get; init; }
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
/// Binds to open-source ZenStates-Core.dll (powered by Microsoft-signed PawnIO with LoadInpOutDriver=false)
/// and enforces strict per-generation RyzenSafetyEnvelope clamps before EVERY hardware write.
/// </summary>
public sealed class RyzenSmuBridge : IDisposable
{
    private readonly CpuTopologyInfo _topology;
    private object? _zenStatesCpu;
    private Type? _zenStatesCpuType;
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
        DisposeCpuInstance();
        _lastInitDiagnostic = string.Empty;
        IsRunningAsAdmin = CheckIsAdministrator();
        PawnIoDriverInstalled = CheckPawnIoInstalled();

        string zenDll = FindFile("ZenStates-Core.dll");

        if (!string.IsNullOrEmpty(zenDll) && _topology.IsAmdRyzen && _topology.Generation != RyzenGeneration.Unknown)
        {
            TryInitializeZenStatesCore(zenDll);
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

    public LiveHardwareSensors ReadLiveSensors()
    {
        if (ZenStatesCoreLoaded && _zenStatesCpu != null && _zenStatesCpuType != null)
        {
            try
            {
                InvokeOptionalMethod(_zenStatesCpu, _zenStatesCpuType, "RefreshPowerTable");

                // 1. Live CPU Tctl/Tdie temperature via Cpu.GetCpuTemperature()
                double? temp = ReadCpuTemperature(_zenStatesCpu, _zenStatesCpuType);

                // 2. Live Vcore, Current & Package Power from Cpu.powerTable (FIELD!)
                double? vcore = null;
                double? ppt = null;
                double? tdc = null;
                double? edc = null;

                object? pt = _zenStatesCpuType.GetField("powerTable", BindingFlags.Public | BindingFlags.Instance)?.GetValue(_zenStatesCpu)
                          ?? _zenStatesCpuType.GetProperty("powerTable", BindingFlags.Public | BindingFlags.Instance)?.GetValue(_zenStatesCpu);

                if (pt != null)
                {
                    var ptType = pt.GetType();
                    vcore = ReadFloatProperty(pt, ptType, "VDDCR_VDD_VOLTAGE", "VDDCR_VDD_VID");
                    double? vddCurrent = ReadFloatProperty(pt, ptType, "VDDCR_VDD_CURRENT");

                    // Raw PM table indices on Vermeer/Raphael/GraniteRidge: [0]=PPT_LIMIT, [1]=PPT_VALUE, [2]=TDC_LIMIT, [3]=TDC_VALUE
                    var tableObj = ptType.GetProperty("Table")?.GetValue(pt) as float[];
                    if (tableObj != null && tableObj.Length >= 6)
                    {
                        if (tableObj[1] > 1.0f && tableObj[1] < 400.0f) ppt = tableObj[1];
                        if (tableObj[3] > 0.5f && tableObj[3] < 300.0f) tdc = tableObj[3];
                        if (!temp.HasValue && tableObj[5] > 15.0f && tableObj[5] < 115.0f) temp = tableObj[5];
                    }

                    if (!ppt.HasValue && vcore.HasValue && vddCurrent.HasValue && vddCurrent.Value > 0.5)
                    {
                        ppt = vcore.Value * vddCurrent.Value;
                    }
                    if (!tdc.HasValue && vddCurrent.HasValue)
                    {
                        tdc = vddCurrent.Value;
                    }
                }

                if (temp.HasValue || vcore.HasValue || ppt.HasValue)
                {
                    return new LiveHardwareSensors
                    {
                        IsLiveSmuData = true,
                        TctlTempC = temp,
                        VcoreVolts = vcore,
                        PackagePowerWatts = ppt,
                        TdcAmps = tdc,
                        EdcAmps = edc,
                        SourceLabel = "SMU Live (PawnIO)"
                    };
                }
            }
            catch
            {
                // Fall back gracefully
            }
        }

        return new LiveHardwareSensors
        {
            IsLiveSmuData = false,
            SourceLabel = "Native Windows (Zero-WinRing0)"
        };
    }

    /// <summary>
    /// Safely applies PBO2 limits (PPT in mW, TDC/EDC in mA) clamped strictly within RyzenSafetyEnvelope.
    /// </summary>
    public SmuApplyResult ApplyPboLimits(int pptW, int tdcA, int edcA)
    {
        var env = _topology.SafetyEnvelope;
        int safePpt = env.ClampPpt(pptW);
        int safeTdc = env.ClampTdc(tdcA);
        int safeEdc = env.ClampEdc(edcA);

        if (!LiveSmuWriteReady || _zenStatesCpu == null || _zenStatesCpuType == null)
        {
            return new SmuApplyResult
            {
                Success = true,
                SimulatedOnly = true,
                Message = $"Profilo PBO2 validato (PPT {safePpt}W, TDC {safeTdc}A, EDC {safeEdc}A). {StatusSummary}"
            };
        }

        try
        {
            // ZenStates-Core expects milliwatts (W * 1000) and milliamps (A * 1000)
            bool okPpt = InvokeSmuStatusUint(_zenStatesCpu, _zenStatesCpuType, "SetPPTLimit", (uint)(safePpt * 1000));
            bool okTdc = InvokeSmuStatusUint(_zenStatesCpu, _zenStatesCpuType, "SetTDCVDDLimit", (uint)(safeTdc * 1000));
            bool okEdc = InvokeSmuStatusUint(_zenStatesCpu, _zenStatesCpuType, "SetEDCVDDLimit", (uint)(safeEdc * 1000));

            return new SmuApplyResult
            {
                Success = okPpt || okTdc || okEdc,
                SimulatedOnly = false,
                Message = $"SMU Live applicato: PPT={safePpt}W ({(okPpt ? "OK" : "N/A")}), TDC={safeTdc}A ({(okTdc ? "OK" : "N/A")}), EDC={safeEdc}A ({(okEdc ? "OK" : "N/A")})."
            };
        }
        catch (Exception ex)
        {
            return new SmuApplyResult { Success = false, Message = $"Errore applicazione PBO2 SMU: {ex.GetBaseException().Message}" };
        }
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

        if (!LiveSmuWriteReady || _zenStatesCpu == null || _zenStatesCpuType == null)
        {
            return new SmuApplyResult
            {
                Success = true,
                SimulatedOnly = true,
                Message = $"Curve Optimizer validato ({offsets.Count} core, range sicuro {env.MinCoOffset}..+{env.MaxCoOffset})."
            };
        }

        try
        {
            int applied = 0;
            var makeMask = _zenStatesCpuType.GetMethod("MakeCoreMask", new[] { typeof(uint), typeof(uint), typeof(uint) });
            var setSingleMask = _zenStatesCpuType.GetMethod("SetPsmMarginSingleCore", new[] { typeof(uint), typeof(int) });
            var setSingleCcd = _zenStatesCpuType.GetMethod("SetPsmMarginSingleCore", new[] { typeof(uint), typeof(uint), typeof(uint), typeof(int) });

            foreach (var kv in offsets)
            {
                int safeCo = env.ClampCo(kv.Value);
                var mapping = _topology.CoreMappings.FirstOrDefault(m => m.PhysicalCoreIndex == kv.Key);
                uint ccd = (uint)(mapping?.CcdIndex ?? (kv.Key / 8));
                uint coreInCcd = (uint)(kv.Key % 8);

                bool ok = false;
                if (setSingleCcd != null)
                {
                    object? res = setSingleCcd.Invoke(_zenStatesCpu, new object[] { coreInCcd, ccd, 0u, safeCo });
                    ok = res is bool b && b;
                }
                else if (setSingleMask != null)
                {
                    uint mask = makeMask != null && makeMask.Invoke(_zenStatesCpu, new object[] { coreInCcd, ccd, 0u }) is uint m
                        ? m
                        : (uint)kv.Key;
                    object? res = setSingleMask.Invoke(_zenStatesCpu, new object[] { mask, safeCo });
                    ok = res is bool b && b;
                }

                if (ok) applied++;
            }

            return new SmuApplyResult
            {
                Success = applied > 0,
                SimulatedOnly = false,
                Message = $"Curve Optimizer applicato LIVE su {applied}/{offsets.Count} core via SMU."
            };
        }
        catch (Exception ex)
        {
            return new SmuApplyResult { Success = false, Message = $"Errore CO SMU: {ex.GetBaseException().Message}" };
        }
    }

    /// <summary>
    /// Safely applies All-Core frequency and voltage (used by Manual OC and Hybrid OC P2),
    /// strictly enforcing voltage and frequency hardware ceilings.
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

        if (!LiveSmuWriteReady || _zenStatesCpu == null || _zenStatesCpuType == null)
        {
            return new SmuApplyResult
            {
                Success = true,
                SimulatedOnly = true,
                Message = $"Target All-Core OC validato ({safeFreq} MHz @ {safeVolt:F3}V, entro limite sicuro {env.HardMaxVoltageV:F3}V)."
            };
        }

        try
        {
            InvokeOptionalMethod(_zenStatesCpu, _zenStatesCpuType, "EnableOcMode");
            uint vid = VoltsToSvi2Vid(safeVolt);
            bool okVolt = InvokeSmuStatusUint(_zenStatesCpu, _zenStatesCpuType, "SetOverclockCpuVid", vid);
            bool okFreq = InvokeBoolUint(_zenStatesCpu, _zenStatesCpuType, "SetFrequencyAllCore", (uint)safeFreq);

            return new SmuApplyResult
            {
                Success = okFreq || okVolt,
                SimulatedOnly = false,
                Message = $"All-Core OC applicato LIVE: {safeFreq} MHz @ {safeVolt:F3}V (VID 0x{vid:X2})."
            };
        }
        catch (Exception ex)
        {
            return new SmuApplyResult { Success = false, Message = $"Errore applicazione All-Core OC: {ex.GetBaseException().Message}" };
        }
    }

    /// <summary>
    /// Reverts CPU back to safe Precision Boost Overdrive / Auto mode and zeroed CO margins.
    /// </summary>
    public SmuApplyResult RevertToSafeStock()
    {
        if (!LiveSmuWriteReady || _zenStatesCpu == null || _zenStatesCpuType == null)
        {
            return new SmuApplyResult
            {
                Success = true,
                SimulatedOnly = true,
                Message = "Profilo ripristinato ai valori Stock/Sicuri."
            };
        }

        try
        {
            InvokeOptionalMethod(_zenStatesCpu, _zenStatesCpuType, "DisableOcMode");
            var env = _topology.SafetyEnvelope;
            InvokeSmuStatusUint(_zenStatesCpu, _zenStatesCpuType, "SetPPTLimit", (uint)(env.DefaultPptW * 1000));
            InvokeSmuStatusUint(_zenStatesCpu, _zenStatesCpuType, "SetTDCVDDLimit", (uint)(env.DefaultTdcA * 1000));
            InvokeSmuStatusUint(_zenStatesCpu, _zenStatesCpuType, "SetEDCVDDLimit", (uint)(env.DefaultEdcA * 1000));

            var setAll = _zenStatesCpuType.GetMethod("SetPsmMarginAllCores", new[] { typeof(int) });
            setAll?.Invoke(_zenStatesCpu, new object[] { 0 });

            return new SmuApplyResult
            {
                Success = true,
                SimulatedOnly = false,
                Message = "SMU ripristinato LIVE in sicurezza a Stock / PBO Auto (CO = 0)."
            };
        }
        catch (Exception ex)
        {
            return new SmuApplyResult { Success = false, Message = $"Errore ripristino Stock SMU: {ex.GetBaseException().Message}" };
        }
    }

    public static uint VoltsToSvi2Vid(double volts)
    {
        double clamped = Math.Clamp(volts, 0.800, 1.350);
        int vid = (int)Math.Round((1.550 - clamped) / 0.00625);
        return (uint)Math.Clamp(vid, 0x20, 0x78);
    }

    private void TryInitializeZenStatesCore(string dllPath)
    {
        try
        {
            var asm = Assembly.LoadFrom(dllPath);
            var cpuType = asm.GetType("ZenStates.Core.Cpu");
            if (cpuType == null)
            {
                _lastInitDiagnostic = "Tipo ZenStates.Core.Cpu non trovato nella DLL.";
                return;
            }

            object? instance = null;
            var optionsType = asm.GetType("ZenStates.Core.CoreOptions");
            var ctorWithOptions = optionsType != null ? cpuType.GetConstructor(new[] { optionsType }) : null;

            if (ctorWithOptions != null && optionsType != null)
            {
                object? opts = Activator.CreateInstance(optionsType);
                if (opts != null)
                {
                    // Explicitly disable legacy inpoutx64 so ONLY signed PawnIO is used!
                    optionsType.GetProperty("LoadInpOutDriver")?.SetValue(opts, false);
                }
                instance = ctorWithOptions.Invoke(new[] { opts });
            }
            else
            {
                instance = Activator.CreateInstance(cpuType);
            }

            if (instance == null)
            {
                _lastInitDiagnostic = "Impossibile istanziare ZenStates.Core.Cpu.";
                return;
            }

            // Check ZenStates-Core Status / LastError
            object? statusObj = cpuType.GetProperty("Status")?.GetValue(instance);
            string statusStr = statusObj?.ToString() ?? "OK";
            var lastErr = cpuType.GetProperty("LastError")?.GetValue(instance) as Exception;

            if (statusStr.Equals("OK", StringComparison.OrdinalIgnoreCase) ||
                statusStr.Equals("PARTIALLY_OK", StringComparison.OrdinalIgnoreCase))
            {
                _zenStatesCpu = instance;
                _zenStatesCpuType = cpuType;
                ZenStatesCoreLoaded = true;
            }
            else
            {
                _lastInitDiagnostic = $"Status={statusStr}" + (lastErr != null ? $" ({lastErr.Message})" : "");
                if (instance is IDisposable disp) disp.Dispose();
            }
        }
        catch (Exception ex)
        {
            ZenStatesCoreLoaded = false;
            _lastInitDiagnostic = ex.GetBaseException().Message;
        }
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

    private static double? ReadCpuTemperature(object cpu, Type cpuType)
    {
        try
        {
            var m = cpuType.GetMethod("GetCpuTemperature", Type.EmptyTypes);
            if (m != null)
            {
                object? res = m.Invoke(cpu, null);
                if (res is float f && !float.IsNaN(f) && f > 5f && f < 120f) return f;
                if (res is double d && !double.IsNaN(d) && d > 5.0 && d < 120.0) return d;
            }
        }
        catch { }
        return null;
    }

    private static void InvokeOptionalMethod(object obj, Type type, string methodName)
    {
        var m = type.GetMethod(methodName, Type.EmptyTypes);
        m?.Invoke(obj, null);
    }

    private static bool InvokeSmuStatusUint(object obj, Type type, string methodName, uint value)
    {
        var m = type.GetMethod(methodName, new[] { typeof(uint) });
        if (m == null) return false;
        object? res = m.Invoke(obj, new object[] { value });
        if (res == null) return false;
        return res.ToString()?.Equals("OK", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static bool InvokeBoolUint(object obj, Type type, string methodName, uint value)
    {
        var m = type.GetMethod(methodName, new[] { typeof(uint) });
        if (m == null) return false;
        object? res = m.Invoke(obj, new object[] { value });
        return res is bool b && b;
    }

    private static double? ReadFloatProperty(object obj, Type type, params string[] names)
    {
        foreach (string name in names)
        {
            var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop != null)
            {
                object? val = prop.GetValue(obj);
                if (val is float f && !float.IsNaN(f) && f > 0.01f) return f;
                if (val is double d && !double.IsNaN(d) && d > 0.01) return d;
            }
        }
        return null;
    }

    private void DisposeCpuInstance()
    {
        if (_zenStatesCpu is IDisposable disp)
        {
            try { disp.Dispose(); } catch { }
        }
        _zenStatesCpu = null;
        _zenStatesCpuType = null;
        ZenStatesCoreLoaded = false;
    }

    public void Dispose()
    {
        DisposeCpuInstance();
    }
}
