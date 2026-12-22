using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace RyzenTuner.Services;

/// <summary>
/// Dynamic live IT / EN UI localization service.
/// 1) Supports XAML bindings via `{Binding Loc[KeyName]}`
/// 2) Losslessly translates static visual-tree UI controls across ALL 14 tabs (TextBlock, Button,
///    CheckBox, RadioButton, DataGridColumn headers &amp; ToolTips) while preserving every data binding
///    and restoring 100% original Italian text when switching back!
/// </summary>
public sealed class LocalizationService : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private static readonly DependencyProperty OriginalItTextProperty = DependencyProperty.RegisterAttached(
        "OriginalItText", typeof(string), typeof(LocalizationService), new PropertyMetadata(null));

    private static readonly DependencyProperty OriginalItTooltipProperty = DependencyProperty.RegisterAttached(
        "OriginalItTooltip", typeof(string), typeof(LocalizationService), new PropertyMetadata(null));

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

    public string TranslatePhrase(string italianText)
    {
        if (string.IsNullOrWhiteSpace(italianText) || !IsEnglish) return italianText;
        string trimmed = italianText.Trim();
        if (PhraseItToEn.TryGetValue(trimmed, out string? exact)) return exact;

        // Clean fallback for compound labels with common Italian technical terms
        string result = trimmed;
        foreach (var kv in FallbackReplacements)
        {
            if (result.Contains(kv.Key, StringComparison.Ordinal))
            {
                result = result.Replace(kv.Key, kv.Value, StringComparison.Ordinal);
            }
        }
        return result;
    }

    /// <summary>
    /// Walks the WPF logical &amp; visual tree and translates all non-data-bound static UI text
    /// (Headers, Buttons, CheckBoxes, RadioButtons, TextBlocks, DataGrid columns &amp; ToolTips)
    /// losslessly between Italian and English.
    /// </summary>
    public void ApplyToVisualTree(DependencyObject? root)
    {
        if (root == null) return;
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        WalkAndTranslate(root, visited);
    }

    private void WalkAndTranslate(object node, HashSet<object> visited)
    {
        if (!visited.Add(node)) return;

        if (node is FrameworkElement fe)
        {
            // Translate static string ToolTips
            if (!BindingOperations.IsDataBound(fe, FrameworkElement.ToolTipProperty) && fe.ToolTip is string tip && !string.IsNullOrWhiteSpace(tip))
            {
                string? origTip = (string?)fe.GetValue(OriginalItTooltipProperty);
                if (origTip == null)
                {
                    origTip = tip;
                    fe.SetValue(OriginalItTooltipProperty, origTip);
                }
                fe.ToolTip = IsEnglish ? TranslatePhrase(origTip) : origTip;
            }
        }

        if (node is TextBlock tb)
        {
            if (!BindingOperations.IsDataBound(tb, TextBlock.TextProperty) && tb.Inlines.Count <= 1 && !string.IsNullOrWhiteSpace(tb.Text))
            {
                string? orig = (string?)tb.GetValue(OriginalItTextProperty);
                if (orig == null)
                {
                    orig = tb.Text;
                    tb.SetValue(OriginalItTextProperty, orig);
                }
                tb.Text = IsEnglish ? TranslatePhrase(orig) : orig;
            }
        }
        else if (node is ContentControl cc && cc is not Window)
        {
            if (!BindingOperations.IsDataBound(cc, ContentControl.ContentProperty) && cc.Content is string contentStr && !string.IsNullOrWhiteSpace(contentStr))
            {
                string? orig = (string?)cc.GetValue(OriginalItTextProperty);
                if (orig == null)
                {
                    orig = contentStr;
                    cc.SetValue(OriginalItTextProperty, orig);
                }
                cc.Content = IsEnglish ? TranslatePhrase(orig) : orig;
            }
        }
        else if (node is DataGrid dg)
        {
            foreach (var col in dg.Columns)
            {
                if (col.Header is string hdr && !string.IsNullOrWhiteSpace(hdr))
                {
                    string? orig = (string?)col.GetValue(OriginalItTextProperty);
                    if (orig == null)
                    {
                        orig = hdr;
                        col.SetValue(OriginalItTextProperty, orig);
                    }
                    col.Header = IsEnglish ? TranslatePhrase(orig) : orig;
                }
            }
        }

        if (node is DependencyObject dep)
        {
            // Traverse logical children first (catches collapsed tabs that aren't in visual tree yet!)
            foreach (object child in LogicalTreeHelper.GetChildren(dep))
            {
                if (child != null) WalkAndTranslate(child, visited);
            }

            // Also traverse visual children when available
            if (dep is Visual || dep is System.Windows.Media.Media3D.Visual3D)
            {
                int count = VisualTreeHelper.GetChildrenCount(dep);
                for (int i = 0; i < count; i++)
                {
                    var vChild = VisualTreeHelper.GetChild(dep, i);
                    if (vChild != null) WalkAndTranslate(vChild, visited);
                }
            }
        }
    }

    private static readonly Dictionary<string, string> It = new(StringComparer.Ordinal)
    {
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
        ["NavGpu"] = "🎮  GPU Lab (AMD / NV)",
        ["NavAdvisor"] = "🚀  FPS Bottleneck Advisor",
        ["NavSettings"] = "⚙   Impostazioni & HUD",
        ["NavGuide"] = "📖  Guida Completa",
        ["NavAbout"] = "©   Hypekagest",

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

        ["CompareHeader"] = "📊 MISURA GUADAGNO REALE (PRIMA VS DOPO)",
        ["CompareSaveBefore"] = "📸 Salva Baseline (Prima)",
        ["CompareMeasureAfter"] = "🚀 Misura Dopo (3s)",
        ["CompareCopyMd"] = "📋 Copia Report",
        ["CompareReset"] = "↺ Azzera",

        ["GpuProfileLabel"] = "Profilo GPU:",
        ["GpuSaveProfileBtn"] = "💾 Salva Profilo",
        ["GpuNewProfileBtn"] = "＋ Nuovo",
        ["GpuApplyLiveBtn"] = "⚡ Applica Live",
        ["GpuResetStockBtn"] = "↺ Stock",
        ["GpuCardCoreTitle"] = "⚡ GPU TUNING — FREQUENZA & CURVA V/F",
        ["GpuCardVramTitle"] = "🧬 VRAM & POWER TUNING",
        ["GpuCardFanTitle"] = "🌀 FAN TUNING — CURVA VENTOLE INTERATTIVA",
        ["GpuCardAiTitle"] = "🤖 RADEON AI & STRESS TEST AUTOMATICO",
        ["GpuCardReadbackTitle"] = "🔄 READBACK DRIVER ADLX & EXPORT ADRENALIN (.XML)",
        ["GpuVoltCurveNote"] = "Nota RDNA 2/3: lo slider Voltaggio agisce come offset sulla curva V/F (non è un voltaggio fisso: a carichi leggeri scende, al boost massimo può richiedere fino al tetto VBIOS).",

        ["NvHeaderBadge"] = "NVIDIA GEFORCE TUNING (NVML + NVAPI LIVE • GTX 1000 → RTX 5000)",
        ["NvApplyLive"] = "⚡ Applica Live (NVIDIA NVML)",
        ["NvResetStock"] = "↺ Stock GPU",
        ["NvPresetSafe"] = "🛡 Gaming-Safe",
        ["NvDisclaimerNote"] = "Supporto nativo NVML+NVAPI per NVIDIA GeForce GTX 1000 (Pascal), GTX 1600 / RTX 2000 (Turing), RTX 3000 (Ampere), RTX 4000 (Ada) e RTX 5000 (Blackwell). Nessun driver esterno richiesto!"
    };

    private static readonly Dictionary<string, string> En = new(StringComparer.Ordinal)
    {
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
        ["NavGpu"] = "🎮  GPU Lab (AMD / NV)",
        ["NavAdvisor"] = "🚀  FPS Bottleneck Advisor",
        ["NavSettings"] = "⚙   Settings & HUD",
        ["NavGuide"] = "📖  Complete Guide",
        ["NavAbout"] = "©   Hypekagest",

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

        ["CompareHeader"] = "📊 MEASURE REAL GAIN (BEFORE VS AFTER)",
        ["CompareSaveBefore"] = "📸 Save Baseline (Before)",
        ["CompareMeasureAfter"] = "🚀 Measure After (3s)",
        ["CompareCopyMd"] = "📋 Copy Report",
        ["CompareReset"] = "↺ Reset",

        ["GpuProfileLabel"] = "GPU Profile:",
        ["GpuSaveProfileBtn"] = "💾 Save Profile",
        ["GpuNewProfileBtn"] = "＋ New",
        ["GpuApplyLiveBtn"] = "⚡ Apply Live",
        ["GpuResetStockBtn"] = "↺ Stock",
        ["GpuCardCoreTitle"] = "⚡ GPU TUNING — CLOCK & V/F CURVE",
        ["GpuCardVramTitle"] = "🧬 VRAM & POWER TUNING",
        ["GpuCardFanTitle"] = "🌀 FAN TUNING — INTERACTIVE FAN CURVE",
        ["GpuCardAiTitle"] = "🤖 RADEON AI & AUTO STRESS TEST",
        ["GpuCardReadbackTitle"] = "🔄 ADLX DRIVER READBACK & ADRENALIN EXPORT (.XML)",
        ["GpuVoltCurveNote"] = "RDNA 2/3 note: Voltage acts as a dynamic V/F curve offset (not a fixed voltage lock: it drops at light loads and may request up to VBIOS stock at peak boost).",

        ["NvHeaderBadge"] = "NVIDIA GEFORCE TUNING (NVML + NVAPI LIVE • GTX 1000 → RTX 5000)",
        ["NvApplyLive"] = "⚡ Apply Live (NVIDIA NVML)",
        ["NvResetStock"] = "↺ Stock GPU",
        ["NvPresetSafe"] = "🛡 Gaming-Safe",
        ["NvDisclaimerNote"] = "Native NVML+NVAPI support for NVIDIA GeForce GTX 1000 (Pascal), GTX 1600 / RTX 2000 (Turing), RTX 3000 (Ampere), RTX 4000 (Ada) & RTX 5000 (Blackwell). Zero external drivers needed!"
    };

    private static readonly Dictionary<string, string> PhraseItToEn = new(StringComparer.Ordinal)
    {
        // Window & Top Bar
        ["Riduci a icona"] = "Minimize",
        ["Ingrandisci"] = "Maximize",
        ["Chiudi"] = "Close",
        ["Passa tra EZ Mode (semplificata per tutti) e Advanced Mode (tutti i controlli esperti)"] = "Switch between EZ Mode (simplified) and Advanced Mode (all expert controls)",
        ["⬇ Scarica e Aggiorna Ora"] = "⬇ Download & Update Now",
        ["⬇ Aggiorna Ora"] = "⬇ Update Now",
        ["📄 Note Release"] = "📄 Release Notes",
        ["Nascondi avviso"] = "Dismiss notice",

        // Control Center & Telemetry
        ["CLOCK PICCO"] = "PEAK CLOCK",
        ["CARICO CPU"] = "CPU LOAD",
        ["TEMP TCTL"] = "TCTL TEMP",
        ["VCORE / VID"] = "VCORE / VID",
        ["POTENZA PPT"] = "PPT POWER",
        ["WHEA 14 GG"] = "WHEA 14D",
        ["VDROOP LIVE & VRM LLC"] = "LIVE VDROOP & VRM LLC",
        ["CLOCK STRETCHING"] = "CLOCK STRETCHING",
        ["BOTTLENECK LIMITER"] = "BOTTLENECK LIMITER",
        ["VSOC & INFINITY FABRIC"] = "VSOC & INFINITY FABRIC",
        ["MARGINE TERMICO"] = "THERMAL HEADROOM",
        ["EFFICIENZA & VCORE"] = "EFFICIENCY & VCORE",
        ["MODALITÀ OPERATIVA & LIMITI PBO2"] = "OPERATING MODE & PBO2 LIMITS",
        ["ECO / STOCK"] = "ECO / STOCK",
        ["Massima efficienza, temperature basse, limiti sicuri."] = "Max efficiency, low temperatures, safe limits.",
        ["PBO2 + CURVE OPTIMIZER"] = "PBO2 + CURVE OPTIMIZER",
        ["PBO2 + Curve Optimizer attivo per massimi FPS e boost."] = "PBO2 + Curve Optimizer active for max FPS and boost.",
        ["HYBRID OC (P1 ↔ P2)"] = "HYBRID OC (P1 ↔ P2)",
        ["PBO2 in gaming + All-Core OC controllato sotto carico."] = "PBO2 in gaming + controlled All-Core OC under heavy load.",
        ["MANUAL ALL-CORE OC"] = "MANUAL ALL-CORE OC",
        ["Frequenza e Vcore fissi entro i limiti sicuri CPU."] = "Fixed all-core frequency & Vcore within safe CPU limits.",
        ["Undervolt per-core e boost dinamico ottimizzato."] = "Per-core undervolt and optimized dynamic boost.",
        ["⚡ Applica Live (SMU)"] = "⚡ Apply Live (SMU)",
        ["Applica Live (SMU)"] = "Apply Live (SMU)",
        ["↺ Ripristina Stock"] = "↺ Restore Stock",
        ["Ripristina Stock"] = "Restore Stock",
        ["💾 Salva Profilo"] = "💾 Save Profile",
        ["Salva Profilo"] = "Save Profile",
        ["CORE TOPOLOGY & CURVE OPTIMIZER PER-CORE"] = "CORE TOPOLOGY & PER-CORE CURVE OPTIMIZER",
        ["CO Rapido Tutti i Core"] = "Quick All-Core CO",
        ["Applica Tutti"] = "Apply All",
        ["Applica CO Sugg."] = "Apply Suggested CO",
        ["PROFILES TABLE"] = "PROFILES TABLE",
        ["1T-4T • ALL (GAME) • ALL (AVX2) • AUTO-TUNER • CUSTOM (salvati automaticamente)"] = "1T-4T • ALL (GAME) • ALL (AVX2) • AUTO-TUNER • CUSTOM (auto-saved)",
        ["⚡ Applica Profilo Selezionato (SMU Live)"] = "⚡ Apply Selected Profile (SMU Live)",
        ["🗑 Elimina"] = "🗑 Delete",
        ["Elimina"] = "Delete",
        ["AUXILIARY CO TABLE"] = "AUXILIARY CO TABLE",
        ["CONSOLE EVENTI LIVE (TRASCINA IL DIVISORE SOTTO PER INGRANDIRE)"] = "LIVE EVENT CONSOLE (DRAG DIVIDER BELOW TO RESIZE)",
        ["Profilo"] = "Profile",
        ["Stato"] = "Status",
        ["Azioni"] = "Actions",
        ["Media Core"] = "Core Avg",
        ["CO Attuale"] = "Current CO",
        ["CO Suggerito"] = "Suggested CO",
        ["CO Predetto AI"] = "AI Predicted CO",
        ["Rischio WHEA"] = "WHEA Risk",
        ["Qualità"] = "Quality",
        ["Utilizzo"] = "Load",
        ["Durata"] = "Duration",
        ["Tipo Errore"] = "Error Type",
        ["Data / Ora"] = "Date / Time",
        ["Dettaglio Convergenza"] = "Convergence Details",

        // Auto-Tuner CO
        ["AUTO-TUNER CURVE OPTIMIZER"] = "CURVE OPTIMIZER AUTO-TUNER",
        ["▶  AVVIA AUTO-TUNER TUTTI I CORE"] = "▶  START ALL-CORE CO AUTO-TUNER",
        ["Arresta Diagnostica"] = "Stop Diagnostic",
        ["Cicli"] = "Passes",
        ["Sec/Core"] = "Sec/Core",
        ["Step -CO"] = "Step -CO",
        ["Usa entrambi i thread SMT del core"] = "Use both SMT threads per core",
        ["Auto-avanza CO tra i cicli (ricerca limite)"] = "Auto-advance CO between passes (limit search)",
        ["Arresta al primo errore WHEA"] = "Stop on first WHEA error",
        ["🔄 Modalità CoreCycler 24/7 (alterna Carico ↔ DCFR Idle 1T)"] = "🔄 CoreCycler 24/7 Mode (alternates Load ↔ DCFR Idle 1T)",
        ["⚙ Tool Esterno (y-cruncher / Prime95)"] = "⚙ External Tool (y-cruncher / Prime95)",
        ["Usa eseguibile esterno"] = "Use external executable",
        ["Sfoglia"] = "Browse",
        ["Preset y-cruncher"] = "y-cruncher Preset",
        ["Argomenti:"] = "Arguments:",
        ["Rapido 15s"] = "Quick 15s",
        ["Standard 30s"] = "Standard 30s",
        ["Deep 60s"] = "Deep 60s",
        ["Stock 0"] = "Stock 0",
        ["Massimo undervolt"] = "Max undervolt",
        ["Consigliato Daily"] = "Daily Recommended",
        ["Top prestazioni safe"] = "Top safe performance",

        // Hybrid & Manual OC
        ["HYBRID OC AUTOMATICO"] = "AUTOMATIC HYBRID OC",
        ["P1 • GAMING / LEGGERO"] = "P1 • GAMING / LIGHT LOAD",
        ["P2 • CARICO PESANTE"] = "P2 • HEAVY ALL-CORE LOAD",
        ["⚙ Impostazioni avanzate Hybrid OC (opzionale)"] = "⚙ Advanced Hybrid OC Settings (optional)",
        ["Soglia ingresso P2 All-Core (Carico %)"] = "P2 All-Core Enter Threshold (Load %)",
        ["Soglia ritorno P1 Gaming (Carico %)"] = "P1 Gaming Return Threshold (Load %)",
        ["Isteresi switch (sec)"] = "Switch Hysteresis (sec)",
        ["Abort Termico (°C)"] = "Thermal Abort (°C)",
        ["Ripristina automaticamente su errore WHEA"] = "Auto-revert on WHEA error",
        ["AUTO-TUNER & TARGET OVERCLOCK ALL-CORE"] = "ALL-CORE OVERCLOCK AUTO-TUNER & TARGET",
        ["1. TROVA AUTOMATICAMENTE FREQUENZA & TENSIONE SICURA"] = "1. AUTOMATICALLY FIND SAFE FREQUENCY & VOLTAGE",
        ["▶  AVVIA ALL-CORE OC"] = "▶  START ALL-CORE OC",
        ["2. MODALITÀ GAMING: OVERCLOCK ATTIVO ALL (GAME) CON DOPPIA VERIFICA 2/2"] = "2. GAMING MODE: ACTIVE ALL (GAME) OVERCLOCK WITH 2/2 DOUBLE VERIFY",
        ["🎮  AVVIA GAMING OC AUTO"] = "🎮  START GAMING OC AUTO",
        ["3. TARGET ALL-CORE ATTIVO (AGGIORNATO DALL'AUTO-TUNER)"] = "3. ACTIVE ALL-CORE TARGET (UPDATED BY AUTO-TUNER)",
        ["Frequenza Target All-Core / P2"] = "Target All-Core / P2 Frequency",
        ["Tensione Vcore Target"] = "Target Vcore Voltage",
        ["Applica All-Core OC"] = "Apply All-Core OC",
        ["Arresta"] = "Stop",
        ["SICURO"] = "SAFE",
        ["BILANCIATO"] = "BALANCED",
        ["PERFORMANCE"] = "PERFORMANCE",

        // Benchmark & Charts
        ["BENCHMARK SINGLE-CORE / MULTI-CORE (AVX2 + INTEGER)"] = "SINGLE-CORE / MULTI-CORE BENCHMARK (AVX2 + INTEGER)",
        ["▶ Avvia Benchmark"] = "▶ Run Benchmark",
        ["Imposta Baseline"] = "Set Baseline",
        ["Esporta Report .MD"] = "Export .MD Report",
        ["Durata (s):"] = "Duration (s):",
        ["Max Boost Rilevato"] = "Peak Boost Detected",

        // BIOS & Profiles
        ["PROFILI PBO2 & BIOS"] = "PBO2 & BIOS PROFILES",
        ["Crea Nuovo"] = "Create New",
        ["⬆ Importa Profilo (.json)"] = "⬆ Import Profile (.json)",
        ["⬇ Esporta Profilo (.json)"] = "⬇ Export Profile (.json)",
        ["Esporta Guida BIOS"] = "Export BIOS Guide",
        ["📂 Apri Cartella Salvataggi (Condivisa tra versioni)"] = "📂 Open Profiles Folder (Shared across versions)",
        ["SCHEDA BIOS / UEFI PRONTA ALL'USO"] = "READY-TO-USE BIOS / UEFI GUIDE",
        ["Copia"] = "Copy",
        ["Esporta .TXT"] = "Export .TXT",

        // System / PawnIO / Power / WHEA
        ["BRIDGE SMU LIVE (ZERO-WINRING0 • PAWNIO + ZENSTATES-CORE)"] = "LIVE SMU BRIDGE (ZERO-WINRING0 • PAWNIO + ZENSTATES-CORE)",
        ["⬇ Installa PawnIO (1-Click)"] = "⬇ Install PawnIO (1-Click)",
        ["⬇ Scarica ZenStates-Core.dll"] = "⬇ Download ZenStates-Core.dll",
        ["Ricarica SMU"] = "Reload SMU",
        ["Apri Modules"] = "Open Modules",
        ["PIANO ENERGETICO WINDOWS"] = "WINDOWS POWER PLAN",
        ["Applica Piano"] = "Apply Plan",
        ["AVVIO AUTOMATICO CON WINDOWS & PROTEZIONE ANTI-CRASH"] = "WINDOWS AUTO-STARTUP & ANTI-CRASH GUARD",
        ["Avvia ridotto a icona quando parte con Windows"] = "Start minimized when launching with Windows",
        ["Aggiorna WHEA"] = "Refresh WHEA",
        ["📦 Esporta Log Locale (.zip)"] = "📦 Export Local Log (.zip)",
        ["📦 Log Diagnostico"] = "📦 Diagnostic Log",
        ["📡 Invia Telemetria Ora"] = "📡 Send Telemetry Now",

        // AI & Cloud Fleet
        ["RYZENPILOT AI & CLOUD FLEET AUTOPILOT (100% ANONIMO)"] = "RYZENPILOT AI & CLOUD FLEET AUTOPILOT (100% ANONYMOUS)",
        ["SILICON QUALITY SCORE"] = "SILICON QUALITY SCORE",
        ["RISCHIO WHEA STIMATO (AI)"] = "ESTIMATED WHEA RISK (AI)",
        ["Appresi dai tuoi test"] = "Learned from your tests",
        ["Dati Bayesiani globali"] = "Global Bayesian priors",
        ["Regressione Logistica SGD"] = "SGD Logistic Regression",
        ["🎯 Applica Predizioni AI al Profilo"] = "🎯 Apply AI Predictions to Profile",
        ["☁ Scarica Priors Cloud Fleet"] = "☁ Sync Cloud Fleet Priors",
        ["⬆ Carica / Esporta Sessione Anonima"] = "⬆ Upload / Export Anonymous Session",
        ["Condividi automaticamente risultati anonimi dopo ogni test (Opt-In)"] = "Automatically share anonymous results after each test (Opt-In)",
        ["ANTEPRIMA TELEMETRIA ANONIMA (ZERO DATI PERSONALI)"] = "ANONYMOUS TELEMETRY PREVIEW (ZERO PERSONAL DATA)",

        // Enthusiast Lab
        ["⚠  ENTHUSIAST LAB — AREA SPERIMENTALE E FUNZIONI AVANZATE"] = "⚠  ENTHUSIAST LAB — EXPERIMENTAL & PRO FEATURES",
        ["DISCLAIMER OBBLIGATORIO DI SICUREZZA E RESPONSABILITÀ"] = "MANDATORY SAFETY & RESPONSIBILITY DISCLAIMER",
        ["🔓  Ho compreso i rischi — Sblocca Enthusiast Lab"] = "🔓  I understand the risks — Unlock Enthusiast Lab",
        ["🔒 Blocca Sezione"] = "🔒 Lock Section",
        ["🔒 Blocca"] = "🔒 Lock",
        ["⚠ MODALITÀ ENTHUSIAST ATTIVA — Controlli sperimentali sbloccati (limiti hardware RyzenSafetyEnvelope e protezione X3D sempre attivi)."] = "⚠ ENTHUSIAST MODE ACTIVE — Experimental controls unlocked (RyzenSafetyEnvelope hardware caps & X3D protection always active).",
        ["1. BIOS / SMU LIVE SYNC & CPPC HOTSPOT"] = "1. BIOS / SMU LIVE SYNC & CPPC HOTSPOT",
        ["🔄 Leggi BIOS/SMU Live"] = "🔄 Read Live BIOS/SMU",
        ["⬇ Importa CO BIOS nel Profilo"] = "⬇ Import BIOS CO to Profile",
        ["★ Aggiorna CPPC & CCD"] = "★ Refresh CPPC & CCD",
        ["2. AUTO-CALIBRAZIONE LLC / VRM ADVISOR (10s)"] = "2. LLC / VRM AUTO-CALIBRATION ADVISOR (10s)",
        ["⚡ Avvia Auto-Calibrazione LLC (10s)"] = "⚡ Start LLC Auto-Calibration (10s)",
        ["3. RAM TIMINGS & INFINITY FABRIC ANALYZER"] = "3. RAM TIMINGS & INFINITY FABRIC ANALYZER",
        ["🔄 Leggi IMC"] = "🔄 Read IMC",
        ["🔄 IMC Live"] = "🔄 Live IMC",
        ["4. CURVA V/F (STOCK vs TUNED)"] = "4. V/F CURVE (STOCK vs TUNED)",
        ["ZEN 5 CURVE SHAPER LIVE (MATRICE 5×3 = 15 PUNTI — RYZEN 9000)"] = "ZEN 5 LIVE CURVE SHAPER (5×3 = 15-POINT MATRIX — RYZEN 9000)",
        ["Leggi SMU"] = "Read SMU",
        ["⚡ Applica SMU"] = "⚡ Apply SMU",
        ["DCFR IDLE/C-STATE TESTER & IPC CLOCK-STRETCH GUARD"] = "DCFR IDLE/C-STATE TESTER & IPC CLOCK-STRETCH GUARD",
        ["⚡ Avvia Test DCFR Idle / C-State (Anti-WHEA-18)"] = "⚡ Start DCFR Idle / C-State Test (Anti-WHEA-18)",
        ["Attiva Rilevatore Soglia Clock Stretching (IPC reale) nell'Auto-Tuner CO"] = "Enable real IPC Clock-Stretching threshold detector in CO Auto-Tuner",
        ["APP-AWARE AUTO PROFILE SWITCHER (CPU + RADEON GPU + X3D)"] = "APP-AWARE AUTO PROFILE SWITCHER (CPU + GPU + X3D)",
        ["Auto Switch Giochi ↔ Eco"] = "Auto Switch Games ↔ Eco",
        ["Sync GPU Radeon su Gioco"] = "Sync GPU Profile on Game",
        ["📌 Sposta App Background → CCD1"] = "📌 Pin Background Apps → CCD1",
        ["+ Aggiungi App"] = "+ Add App",
        ["GAMING MICRO-HUD OVERLAY & SILICON LOTTERY CERTIFICATE"] = "GAMING MICRO-HUD OVERLAY & SILICON LOTTERY CERTIFICATE",
        ["Attiva Gaming Micro-HUD Always-On-Top (Click-Through)"] = "Enable Always-On-Top Gaming Micro-HUD (Click-Through)",
        ["⚙ Personalizza Metriche HUD"] = "⚙ Customize HUD Metrics",
        ["🏆 Esporta Silicon Lottery Certificate (.png)"] = "🏆 Export Silicon Lottery Certificate (.png)",
        ["iGPU RADEON CURVE OPTIMIZER & BOOST TUNER"] = "RADEON iGPU CURVE OPTIMIZER & BOOST TUNER",
        ["⚡ Applica Tuning iGPU (SMU)"] = "⚡ Apply iGPU Tuning (SMU)",
        ["⚡ Applica OC CCD"] = "⚡ Apply CCD OC",
        ["⚡ Applica Singolo Core"] = "⚡ Apply Single Core",

        // DRAM OC Lab
        ["DISCLAIMER DI SICUREZZA OVERCLOCK DRAM"] = "DRAM OVERCLOCKING SAFETY DISCLAIMER",
        ["Ho compreso i rischi dell'overclock DRAM e so come fare Clear CMOS in caso di mancato POST."] = "I understand DRAM overclocking risks and know how to Clear CMOS if POST fails.",
        ["🔓  Sblocca DRAM OC Lab"] = "🔓  Unlock DRAM OC Lab",
        ["🔍 Leggi Chip RAM (SPD)"] = "🔍 Read RAM Chip (SPD)",
        ["Apri Ryzen Master"] = "Open Ryzen Master",
        ["🔄 Riavvia nel BIOS UEFI"] = "🔄 Reboot to UEFI BIOS",
        ["PRESET WEB / XMP / EXPO & PREDIZIONE DRAM AI"] = "WEB / XMP / EXPO PRESETS & DRAM AI PREDICTION",
        ["Tutti (DDR4+DDR5)"] = "All (DDR4+DDR5)",
        ["✏  EDITOR TIMING BIOS COMPLETO (INSERIMENTO MANUALE)"] = "✏  FULL MANUAL BIOS TIMING EDITOR",
        ["★  PRESET CONSIGLIATO ACCANTO"] = "★  RECOMMENDED PRESET REFERENCE",
        ["⬅ Copia Tutto nell'Editor Manuale"] = "⬅ Copy All to Manual Editor",
        ["⬅ Carica Preset nell'Editor"] = "⬅ Load Preset to Editor",
        ["FREQUENZA & BUS INFINITY FABRIC"] = "FREQUENCY & INFINITY FABRIC BUS",
        ["TIMING PRIMARI (BIOS)"] = "PRIMARY TIMINGS (BIOS)",
        ["TIMING SECONDARI & REFRESH (tRFC / tREFI / tFAW / SCL)"] = "SECONDARY TIMINGS & REFRESH (tRFC / tREFI / tFAW / SCL)",
        ["TENSIONI SICURE DAILY (CLAMP AUTOMATICO ANTI-DEGRADO: DDR4 ≤ 1.42V • DDR5 ≤ 1.40V)"] = "SAFE DAILY VOLTAGES (AUTO ANTI-DEGRADATION CLAMP: DDR4 ≤ 1.42V • DDR5 ≤ 1.40V)",
        ["TEST STABILITÀ DRAM + BANDA & LATENZA (ADDESTRA AI)"] = "DRAM STABILITY, BANDWIDTH & LATENCY TEST (TRAINS AI)",
        ["⚡ Avvia Test Stabilità"] = "⚡ Run Stability Test",
        ["SCHEDA TIMING DRAM & TENSIONI SICURE PRONTA PER IL BIOS / UEFI (AGGIORNATA IN TEMPO REALE)"] = "READY-TO-APPLY BIOS / UEFI DRAM TIMING & SAFE VOLTAGE SHEET (LIVE)",
        ["🚀  AM5 DDR5 NITRO MODE, MEMORY CONTEXT RESTORE (MCR+PDM) & tREFI TERMICO"] = "🚀  AM5 DDR5 NITRO MODE, MEMORY CONTEXT RESTORE (MCR+PDM) & THERMAL tREFI",
        ["BIOS MCR Enabled (Avvio Rapido)"] = "BIOS MCR Enabled (Fast Boot)",
        ["Temp RAM stimata (°C):"] = "Est. RAM Temp (°C):",
        ["⚡ Applica tREFI Sicuro"] = "⚡ Apply Safe tREFI",

        // GPU Lab (AMD + NVIDIA)
        ["🎮  GPU LAB — AMD RADEON (RX 6000–9000) & NVIDIA GEFORCE (GTX 1000–RTX 5000)"] = "🎮  GPU LAB — AMD RADEON (RX 6000–9000) & NVIDIA GEFORCE (GTX 1000–RTX 5000)",
        ["LIMITAZIONI HARDWARE & DISCLAIMER DI SICUREZZA"] = "HARDWARE LIMITATIONS & SAFETY DISCLAIMER",
        ["Ho compreso i rischi del tuning GPU e accetto la responsabilità nell'uso del GPU Lab."] = "I understand GPU tuning risks and accept responsibility for using GPU Lab.",
        ["🔓  Sblocca GPU Lab"] = "🔓  Unlock GPU Lab",
        ["🛡  NESSUNA GPU SUPPORTATA (AMD RX 6000–9000 / NVIDIA GTX 1000–RTX 5000) RILEVATA"] = "🛡  NO SUPPORTED GPU (AMD RX 6000–9000 / NVIDIA GTX 1000–RTX 5000) DETECTED",
        ["Architetture supportate in questa versione:"] = "Supported architectures in this release:",
        ["CORE / VRAM CLK"] = "CORE / VRAM CLK",
        ["EDGE / HOTSPOT"] = "EDGE / HOTSPOT",
        ["SALUTE PASTA (ΔT)"] = "PASTE HEALTH (ΔT)",
        ["TBP POWER & VOLT"] = "TBP POWER & VOLT",
        ["VENTOLE & CARICO"] = "FANS & LOAD",
        ["TEMP GPU & P-STATE"] = "GPU TEMP & P-STATE",
        ["MEMORIA VRAM"] = "VRAM MEMORY",
        ["ASSORBIMENTO / TDP"] = "POWER DRAW / TDP",
        ["🔄 Leggi Driver ADLX"] = "🔄 Sync from ADLX",
        ["Min Core Clock"] = "Min Core Clock",
        ["Max Core Clock"] = "Max Core Clock",
        ["VRAM Max Frequency (Target ADLX)"] = "VRAM Max Frequency (ADLX Target)",
        ["Power Limit (%)"] = "Power Limit (%)",
        ["VRAM Fast Timing (Latenza Ridotta)"] = "VRAM Fast Timing (Lower Latency)",
        ["Zero-RPM Silenzioso"] = "Silent Zero-RPM",
        ["🛡 Game Crash Guard (Auto-Stabilizza su TDR 4101)"] = "🛡 Game Crash Guard (Auto-Stabilize on TDR 4101)",
        ["⚡ Applica Live (ADLX Verificato)"] = "⚡ Apply Live (ADLX Verified)",
        ["↺ Ripristina Stock GPU"] = "↺ Reset GPU to Stock",
        ["🧠 Calcola Gaming-Safe AI"] = "🧠 Compute Gaming-Safe AI",
        ["⚠ Mi è crashato (Insegna AI)"] = "⚠ It Crashed (Train AI)",
        ["⬇ Esporta Adrenalin (.xml)"] = "⬇ Export Adrenalin (.xml)",
        ["CURVA VENTOLE INTERATTIVA (TRASCINA I 5 PUNTI DIRETTAMENTE SUL GRAFICO)"] = "INTERACTIVE FAN CURVE (DRAG THE 5 POINTS DIRECTLY ON THE GRAPH)",
        ["🍃 Silenziosa"] = "🍃 Quiet",
        ["⚖ Bilanciata"] = "⚖ Balanced",
        ["❄ Gaming"] = "❄ Gaming",
        ["🔒 Velocità Ventola Fissa:"] = "🔒 Fixed Fan Speed:",
        ["🔒 Ventola Fissa Sicura (min 40%):"] = "🔒 Safe Fixed Fan (min 40%):",
        ["⬇ Scarica (1-Click)"] = "⬇ Download (1-Click)",
        ["📂 Sfoglia .exe"] = "📂 Browse .exe",
        ["🔥 Applica Live & Testa GPU (Addestra AI Auto)"] = "🔥 Apply Live & Test GPU (Auto-Train AI)",
        ["🤖 Auto-Tuner Undervolt GPU (-15 mV + Margine Gaming +30 mV)"] = "🤖 GPU Undervolt Auto-Tuner (-15 mV + Gaming Margin +30 mV)",
        ["Anti-Downclock Min Lock (RTX 2000–5000)"] = "Anti-Downclock Min Lock (RTX 2000–5000)",

        // FPS & Bottleneck Advisor
        ["🚀  FPS & BOTTLENECK ADVISOR — ANALISI LIVE IN GIOCO"] = "🚀  FPS & BOTTLENECK ADVISOR — LIVE IN-GAME ANALYSIS",
        ["Registra Partita Live"] = "Record Live Match",
        ["🔄 Scansiona Sistema Ora"] = "🔄 Scan System Now",
        ["🗑 Azzera Sessione"] = "🗑 Reset Session",
        ["UTILIZZO GPU & MARGINE"] = "GPU LOAD & HEADROOM",
        ["CORE SINGOLO PIÙ CARICO"] = "HIGHEST SINGLE CORE",
        ["FPS LIVE (ETW)"] = "LIVE FPS (ETW)",
        ["WATCHDOG SESSIONE MATCH"] = "MATCH SESSION WATCHDOG",
        ["⚡ Blocca Min Clock GPU (Anti-Downclock)"] = "⚡ Lock GPU Min Clock (Anti-Downclock)",
        ["🎯 Attiva ALL (GAME) + Priorità Alta Gioco"] = "🎯 Activate ALL (GAME) + High Game Priority",
        ["📊  REPORT SESSIONE PARTITA (WATCHDOG AUTOMATICO)"] = "📊  MATCH SESSION REPORT (AUTOMATIC WATCHDOG)",
        ["🔍  AUDIT COMPLETO SISTEMA & GAMING (BIOS, WINDOWS, RAM, GPU)"] = "🔍  FULL SYSTEM & GAMING AUDIT (BIOS, WINDOWS, RAM, GPU)",
        ["GPU OTTIMALE"] = "GPU OPTIMAL",
        ["CPU 1T BOUND"] = "CPU 1T BOUND",
        ["STALL RAM/L3"] = "RAM/L3 STALL",
        ["GPU DOWNCLOCK"] = "GPU DOWNCLOCK",
        ["FPS CAP/VSYNC"] = "FPS CAP/VSYNC",
        ["THROTTLING"] = "THROTTLING",
        ["⚡ Applica Fix"] = "⚡ Apply Fix",

        // Settings & HUD & Updates & Backup
        ["⚙  IMPOSTAZIONI GAMING MICRO-HUD OVERLAY (ALWAYS-ON-TOP)"] = "⚙  GAMING MICRO-HUD OVERLAY SETTINGS (ALWAYS-ON-TOP)",
        ["Attiva Gaming Micro-HUD Live (rimane SEMPRE sopra applicazioni, browser e giochi Borderless)"] = "Enable Live Gaming Micro-HUD (ALWAYS on top of apps, browsers & Borderless games)",
        ["Barra Completa"] = "Full Bar",
        ["Radeon Verticale"] = "Radeon Vertical",
        ["Minimale"] = "Minimal",
        ["POSIZIONE, LAYOUT & STILE"] = "POSITION, LAYOUT & STYLE",
        ["Posizione sullo schermo:"] = "Screen Position:",
        ["Layout Verticale (stile Radeon Metrics Overlay)"] = "Vertical Layout (Radeon Metrics style)",
        ["Opacità Sfondo:"] = "Background Opacity:",
        ["Dimensione Carattere:"] = "Font Size:",
        ["METRICHE VISIBILI NELL'OVERLAY (CPU + RADEON GPU)"] = "VISIBLE OVERLAY METRICS (CPU + GPU)",
        ["TELEMETRIA CPU RYZEN"] = "RYZEN CPU TELEMETRY",
        ["TELEMETRIA GPU AMD RADEON & FRAMETIME"] = "GPU TELEMETRY & FRAMETIME",
        ["Profilo Attivo (es. ALL GAME)"] = "Active Profile (e.g. ALL GAME)",
        ["Frequenza CPU Picco (MHz)"] = "Peak CPU Clock (MHz)",
        ["Carico CPU Medio (%)"] = "Average CPU Load (%)",
        ["Temperatura Tctl (°C)"] = "Tctl Temperature (°C)",
        ["Vdroop Reale SVI2 (mV)"] = "Real SVI2 Vdroop (mV)",
        ["Potenza Package PPT (W)"] = "Package Power PPT (W)",
        ["Badge Bottleneck Limiter"] = "Bottleneck Limiter Badge",
        ["GPU Core Clock & VRAM Clock (MHz)"] = "GPU Core Clock & VRAM Clock (MHz)",
        ["GPU Edge & Hotspot Temp (°C)"] = "GPU Edge & Hotspot Temp (°C)",
        ["GPU Power TBP (W) & Ventole (RPM)"] = "GPU Power TBP (W) & Fans (RPM)",
        ["📊 FPS, Frametime & 1% Low Stutter Monitor (anti-cheat safe)"] = "📊 FPS, Frametime & 1% Low Stutter Monitor (anti-cheat safe)",
        ["⌨  SYSTEM TRAY & SCORCIATOIE GLOBALI IN GIOCO"] = "⌨  SYSTEM TRAY & IN-GAME GLOBAL HOTKEYS",
        ["Abilita Scorciatoie Globali (Ctrl+Alt+H = Micro-HUD • Ctrl+Alt+S = Ripristino Stock Emergenza)"] = "Enable Global Hotkeys (Ctrl+Alt+H = Micro-HUD • Ctrl+Alt+S = Emergency Stock Reset)",
        ["💾  BACKUP & RIPRISTINO COMPLETO 1-CLICK (.ZIP)"] = "💾  1-CLICK FULL BACKUP & RESTORE (.ZIP)",
        ["📦 Esporta Backup Completo (.zip)"] = "📦 Export Full Backup (.zip)",
        ["📥 Ripristina da Backup (.zip)"] = "📥 Restore from Backup (.zip)",
        ["🔄  AGGIORNAMENTI AUTOMATICI (GITHUB RELEASES — HYPEKAGEST/RYZENTUNER)"] = "🔄  AUTOMATIC UPDATES (GITHUB RELEASES — HYPEKAGEST/RYZENTUNER)",
        ["Controlla automaticamente nuove release su GitHub all'avvio del programma"] = "Automatically check GitHub for new releases on startup",
        ["🔄 Controlla Aggiornamenti Ora"] = "🔄 Check for Updates Now",
        ["⬇ Scarica & Installa Aggiornamento"] = "⬇ Download & Install Update",
        ["🌐 Apri Pagina GitHub Releases"] = "🌐 Open GitHub Releases Page",
        ["Attiva Game Crash Guard in background (rileva TDR 4101 GPU / WHEA CPU durante i giochi, ammorbidisce il profilo e addestra l'AI)"] = "Enable background Game Crash Guard (detects GPU TDR 4101 / CPU WHEA in games, stabilizes profile & trains AI)",
        ["Attiva Watchdog Automatico in background (raccoglie crash, anomalie SMU/GPU e latenza UI in forma 100% anonima per migliorare RyzenTuner per tutti)"] = "Enable Automatic Background Watchdog (collects anonymous crash, SMU/GPU & UI latency diagnostics)",

        // Guide & About
        ["🌐 Apri Guida Completa nel Browser"] = "🌐 Open Complete Guide in Browser",
        ["🌐 Apri Repository GitHub (Hypekagest/RyzenTuner)"] = "🌐 Open GitHub Repository (Hypekagest/RyzenTuner)",
        ["Creato e sviluppato da Hypekagest © 2026"] = "Created and developed by Hypekagest © 2026",
        ["Copyright © 2026 Hypekagest — Tutti i diritti riservati."] = "Copyright © 2026 Hypekagest — All rights reserved.",
        ["⚠ AVVISO LEGALE — VIETATA LA DISTRIBUZIONE SENZA CONSENSO"] = "⚠ LEGAL NOTICE — DISTRIBUTION WITHOUT CONSENT IS PROHIBITED"
    };

    private static readonly KeyValuePair<string, string>[] FallbackReplacements =
    {
        new("Temperatura", "Temperature"),
        new("Frequenza", "Frequency"),
        new("Tensione", "Voltage"),
        new("Ventole", "Fans"),
        new("Ventola", "Fan"),
        new("Carico", "Load"),
        new("Profilo", "Profile"),
        new("Profili", "Profiles"),
        new("Impostazioni", "Settings"),
        new("Stabilità", "Stability"),
        new("Salva", "Save"),
        new("Applica", "Apply"),
        new("Ripristina", "Restore"),
        new("Aggiorna", "Refresh"),
        new("Esporta", "Export"),
        new("Importa", "Import"),
        new("Elimina", "Delete"),
        new("Avvia", "Start"),
        new("Arresta", "Stop"),
        new("Attiva", "Enable"),
        new("Sicuro", "Safe"),
        new("Sicura", "Safe"),
        new("Manuale", "Manual"),
        new("Automatico", "Automatic"),
        new("Guida", "Guide")
    };
}
