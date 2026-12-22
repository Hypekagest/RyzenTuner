using System.ComponentModel;

namespace RyzenTuner.Services;

/// <summary>
/// Dynamic live IT / EN UI localization service.
/// Bind in XAML with `{Binding Loc[KeyName]}` — switching language updates the entire UI
/// instantaneously without restarting the application.
/// </summary>
public sealed class LocalizationService : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private string _language = "it";

    public string CurrentLanguage => _language;
    public bool IsEnglish => _language == "en";
    public string LanguageSwitchLabel => IsEnglish ? "🇬🇧 EN" : "🇮🇹 IT";
    public string LanguageSwitchTooltip => IsEnglish
        ? "Switch UI language to Italiano (IT)"
        : "Cambia lingua interfaccia in English (EN)";

    public string this[string key] => Get(key);

    public void SetLanguage(string? lang)
    {
        string normalized = string.Equals(lang?.Trim(), "en", StringComparison.OrdinalIgnoreCase) ? "en" : "it";
        if (_language == normalized) return;
        _language = normalized;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLanguage)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnglish)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LanguageSwitchLabel)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LanguageSwitchTooltip)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
    }

    public string ToggleLanguage()
    {
        SetLanguage(IsEnglish ? "it" : "en");
        return _language;
    }

    public string Get(string key)
    {
        if (IsEnglish && En.TryGetValue(key, out string? enVal)) return enVal;
        if (It.TryGetValue(key, out string? itVal)) return itVal;
        return key;
    }

    private static readonly Dictionary<string, string> It = new(StringComparer.Ordinal)
    {
        // Sidebar Navigation
        ["NavHeader"] = "NAVIGAZIONE",
        ["NavControl"] = "⚡  Control Center",
        ["NavAutoTuner"] = "🎯  Auto-Tuner CO",
        ["NavHybrid"] = "🔥  Hybrid & Manual OC",
        ["NavBench"] = "📈  Benchmark & Grafici",
        ["NavBios"] = "🛠  BIOS & Profili",
        ["NavSystem"] = "🛡  PawnIO, Power & WHEA",
        ["NavAiCloud"] = "🧠  RyzenPilot AI & Cloud",
        ["NavEnthusiast"] = "🧪  Enthusiast Lab (PRO)",
        ["NavDram"] = "🧬  DRAM OC Lab",
        ["NavGpu"] = "🎮  GPU Lab (AMD & NVIDIA)",
        ["NavAdvisor"] = "🚀  FPS & Bottleneck Advisor",
        ["NavSettings"] = "⚙   Impostazioni & HUD",
        ["NavGuide"] = "📖  Guida Completa",
        ["NavAbout"] = "©   Hypekagest",

        // EZ Mode
        ["EzSubtitle"] = "EZ Mode — Controlli rapidi e sicuri in 1 click (clicca 'Advanced Mode' in alto per tutte le funzioni esperte)",
        ["EzCardCpu"] = "⚡ PROCESSORE (CPU)",
        ["EzCardGpu"] = "🎮 SCHEDA VIDEO (GPU)",
        ["EzCardStab"] = "🛡 STABILITÀ SISTEMA",
        ["EzCardAdvisor"] = "🚀 FRENI FPS & SISTEMA",
        ["EzProfilesHeader"] = "SCEGLI COSA VUOI FARE IN 1 CLICK (PROFILI SICURI)",
        ["EzEcoTitle"] = "🌿 Silenzioso & Fresco",
        ["EzEcoDesc"] = "Riduce consumi, rumore e temperature (limite 75°C). Ideale per lavoro, studio e silenzio totale.",
        ["EzEcoBtn"] = "🌿 Attiva Silenzioso",
        ["EzGamingTitle"] = "🎮 Gaming Bilanciato",
        ["EzGamingDesc"] = "Massimo boost nei giochi con temperature controllate (PBO2 + Curve Optimizer sicuro).",
        ["EzGamingBtn"] = "🎮 Attiva Gaming",
        ["EzMaxTitle"] = "🚀 Prestazioni Max",
        ["EzMaxDesc"] = "Attiva Hybrid OC dinamico (boost in gioco + massima potenza all-core su carichi pesanti).",
        ["EzMaxBtn"] = "🚀 Attiva Prestazioni Max",
        ["EzAutoTitle"] = "Prima volta? Fai calibrare la CPU in automatico",
        ["EzAutoDesc"] = "Testa ogni core in modo sicuro, trova i valori ottimali senza rischi e li salva automaticamente.",
        ["EzAutoBtn"] = "🎯 Auto-Calibra la mia CPU (1-Click)",
        ["EzStopBtn"] = "⏹ Ferma",
        ["EzTogglesHeader"] = "INTERRUTTORI RAPIDI",
        ["EzToggleHud"] = "Overlay FPS & Temperature in gioco (Micro-HUD)",
        ["EzToggleCrash"] = "Protezione Anti-Crash automatica (Game Crash Guard)",
        ["EzToggleTray"] = "Riduci nella barra di sistema (Tray) alla chiusura",
        ["EzGpuCardHeader"] = "SCHEDA VIDEO & OTTIMIZZAZIONE FPS",
        ["EzGpuApplyBtn"] = "⚡ Applica Profilo GPU Sicuro",
        ["EzAdvisorBtn"] = "🔍 Controlla Freni FPS (Advisor)",
        ["EzRestoreStockBtn"] = "↩ Ripristina Tutto a Stock",
        ["EzAdvancedBtn"] = "⚙ Advanced Mode",

        // Before vs After Compare
        ["CompareHeader"] = "📊 MISURA GUADAGNO REALE (PRIMA VS DOPO)",
        ["CompareSaveBefore"] = "📸 Salva Baseline (Prima)",
        ["CompareMeasureAfter"] = "🚀 Misura Dopo (3s)",
        ["CompareCopyMd"] = "📋 Copia Report",
        ["CompareReset"] = "↺ Azzera",

        // NVIDIA GPU Lab
        ["NvHeaderBadge"] = "NVIDIA GEFORCE LAB (NVML + NVAPI LIVE • GTX 1000 → RTX 5000)",
        ["NvApplyLive"] = "⚡ Applica Live (NVIDIA NVML)",
        ["NvResetStock"] = "↺ Ripristina Stock GPU",
        ["NvPresetSafe"] = "🛡 Carica Gaming-Safe",
        ["NvDisclaimerNote"] = "Supporto nativo NVML+NVAPI per NVIDIA GeForce GTX 1000 (Pascal), GTX 1600 / RTX 2000 (Turing), RTX 3000 (Ampere), RTX 4000 (Ada) e RTX 5000 (Blackwell). Nessun driver esterno richiesto!"
    };

    private static readonly Dictionary<string, string> En = new(StringComparer.Ordinal)
    {
        // Sidebar Navigation
        ["NavHeader"] = "NAVIGATION",
        ["NavControl"] = "⚡  Control Center",
        ["NavAutoTuner"] = "🎯  Auto-Tuner CO",
        ["NavHybrid"] = "🔥  Hybrid & Manual OC",
        ["NavBench"] = "📈  Benchmark & Charts",
        ["NavBios"] = "🛠  BIOS & Profiles",
        ["NavSystem"] = "🛡  PawnIO, Power & WHEA",
        ["NavAiCloud"] = "🧠  RyzenPilot AI & Cloud",
        ["NavEnthusiast"] = "🧪  Enthusiast Lab (PRO)",
        ["NavDram"] = "🧬  DRAM OC Lab",
        ["NavGpu"] = "🎮  GPU Lab (AMD & NVIDIA)",
        ["NavAdvisor"] = "🚀  FPS & Bottleneck Advisor",
        ["NavSettings"] = "⚙   Settings & HUD",
        ["NavGuide"] = "📖  Complete Guide",
        ["NavAbout"] = "©   Hypekagest",

        // EZ Mode
        ["EzSubtitle"] = "EZ Mode — Safe 1-click quick controls (click 'Advanced Mode' at top-right for all expert tabs)",
        ["EzCardCpu"] = "⚡ PROCESSOR (CPU)",
        ["EzCardGpu"] = "🎮 GRAPHICS CARD (GPU)",
        ["EzCardStab"] = "🛡 SYSTEM STABILITY",
        ["EzCardAdvisor"] = "🚀 FPS BOTTLENECKS & AUDIT",
        ["EzProfilesHeader"] = "CHOOSE YOUR 1-CLICK PROFILE (SAFE PRESETS)",
        ["EzEcoTitle"] = "🌿 Quiet & Cool",
        ["EzEcoDesc"] = "Lowers power, fan noise and temperatures (75°C thermal cap). Ideal for work, study and silence.",
        ["EzEcoBtn"] = "🌿 Activate Quiet",
        ["EzGamingTitle"] = "🎮 Balanced Gaming",
        ["EzGamingDesc"] = "Maximum gaming boost clocks with controlled temperatures (safe PBO2 + Curve Optimizer).",
        ["EzGamingBtn"] = "🎮 Activate Gaming",
        ["EzMaxTitle"] = "🚀 Max Performance",
        ["EzMaxDesc"] = "Enables Dynamic Hybrid OC (gaming PBO2 boost + full all-core power under heavy loads).",
        ["EzMaxBtn"] = "🚀 Activate Max Performance",
        ["EzAutoTitle"] = "First time? Let RyzenTuner auto-calibrate your CPU",
        ["EzAutoDesc"] = "Safely tests every core, finds optimal undervolt margins automatically, and saves them.",
        ["EzAutoBtn"] = "🎯 Auto-Calibrate My CPU (1-Click)",
        ["EzStopBtn"] = "⏹ Stop",
        ["EzTogglesHeader"] = "QUICK SWITCHES",
        ["EzToggleHud"] = "In-Game FPS & Temperature Overlay (Micro-HUD)",
        ["EzToggleCrash"] = "Automatic Anti-Crash Protection (Game Crash Guard)",
        ["EzToggleTray"] = "Minimize to System Tray on Close",
        ["EzGpuCardHeader"] = "GRAPHICS CARD & FPS OPTIMIZATION",
        ["EzGpuApplyBtn"] = "⚡ Apply Safe GPU Profile",
        ["EzAdvisorBtn"] = "🔍 Check FPS Bottlenecks (Advisor)",
        ["EzRestoreStockBtn"] = "↩ Restore Everything to Stock",
        ["EzAdvancedBtn"] = "⚙ Advanced Mode",

        // Before vs After Compare
        ["CompareHeader"] = "📊 MEASURE REAL GAIN (BEFORE VS AFTER)",
        ["CompareSaveBefore"] = "📸 Save Baseline (Before)",
        ["CompareMeasureAfter"] = "🚀 Measure After (3s)",
        ["CompareCopyMd"] = "📋 Copy Report",
        ["CompareReset"] = "↺ Reset",

        // NVIDIA GPU Lab
        ["NvHeaderBadge"] = "NVIDIA GEFORCE LAB (NVML + NVAPI LIVE • GTX 1000 → RTX 5000)",
        ["NvApplyLive"] = "⚡ Apply Live (NVIDIA NVML)",
        ["NvResetStock"] = "↺ Reset GPU to Stock",
        ["NvPresetSafe"] = "🛡 Load Gaming-Safe",
        ["NvDisclaimerNote"] = "Native NVML+NVAPI support for NVIDIA GeForce GTX 1000 (Pascal), GTX 1600 / RTX 2000 (Turing), RTX 3000 (Ampere), RTX 4000 (Ada) & RTX 5000 (Blackwell). Zero external drivers needed!"
    };
}
