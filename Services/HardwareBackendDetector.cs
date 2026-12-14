using System.IO;
using Microsoft.Win32;

namespace RyzenTuner.Services;

public sealed class HardwareBackendStatus
{
    public string ActiveBackendName { get; init; } = "Native Windows Safe Backend (Zero-WinRing0)";
    public bool DefenderAndHvciCompatible { get; init; } = true;
    public bool RyzenMasterInstalled { get; init; }
    public bool PawnIoDriverDetected { get; init; }
    public bool LiveSmuWriteAvailable { get; init; }
    public string Details { get; init; } = string.Empty;
}

/// <summary>
/// Clean hardware-access abstraction that intentionally avoids WinRing0 / inpoutx64.
/// Detects official AMD Ryzen Master installation and modern signed PawnIO availability.
/// </summary>
public sealed class HardwareBackendDetector
{
    public HardwareBackendStatus Detect()
    {
        bool ryzenMaster = IsRyzenMasterInstalled();
        bool pawnIo = IsPawnIoInstalled();

        string details;
        if (ryzenMaster)
        {
            details = "Modalità sicura attiva (Zero-WinRing0). AMD Ryzen Master ufficiale rilevato: usa la diagnostica per-core e il monitor WHEA di RyzenTuner, poi esporta o applica i valori su Ryzen Master / BIOS.";
        }
        else if (pawnIo)
        {
            details = "Modalità sicura attiva (Zero-WinRing0). Driver firmato PawnIO rilevato sul sistema: pronto per eventuale estensione SMU senza blocchi Windows Defender / HVCI.";
        }
        else
        {
            details = "Modalità sicura nativa Windows attiva (nessun driver WinRing0/inpoutx64). Telemetria per-core, stress test con affinità hardware, monitoraggio WHEA ed export guida BIOS funzionano nativamente con Defender e HVCI attivi.";
        }

        return new HardwareBackendStatus
        {
            ActiveBackendName = "Native Windows Safe Backend (Zero-WinRing0)",
            DefenderAndHvciCompatible = true,
            RyzenMasterInstalled = ryzenMaster,
            PawnIoDriverDetected = pawnIo,
            LiveSmuWriteAvailable = false,
            Details = details
        };
    }

    private static bool IsRyzenMasterInstalled()
    {
        string defaultPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "AMD", "RyzenMaster", "bin", "AMD Ryzen Master.exe");
        if (File.Exists(defaultPath))
        {
            return true;
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\AMDRyzenMasterDriverV22")
                         ?? Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\AMDRyzenMasterDriverV20")
                         ?? Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\AMDRyzenMasterDriver");
            return key != null;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPawnIoInstalled()
    {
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
}
