using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using RyzenTuner.Controls;

namespace RyzenTuner.Services;

/// <summary>
/// Dynamic live IT / EN UI localization service (v5.1.46).
/// - Uses LogicalTreeHelper ONLY (never descends into WPF ControlTemplate visual children,
///   so data-bound Button/CheckBox/RadioButton ContentPresenters like the IT/EN switch are NEVER stomped!).
/// - Translates TextBlocks, inline Runs, Buttons, CheckBoxes, RadioButtons, DataGrid headers,
///   and ToolTips losslessly (caches original Italian in attached properties for 100% reversible IT <-> EN).
/// </summary>
public sealed class LocalizationService : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public static bool IsEnglishGlobal { get; private set; }

    private static readonly DependencyProperty OriginalItTextProperty = DependencyProperty.RegisterAttached(
        "OriginalItText", typeof(string), typeof(LocalizationService), new PropertyMetadata(null));

    private static readonly DependencyProperty OriginalItTooltipProperty = DependencyProperty.RegisterAttached(
        "OriginalItTooltip", typeof(string), typeof(LocalizationService), new PropertyMetadata(null));

    private static readonly DependencyProperty OriginalItAux1Property = DependencyProperty.RegisterAttached(
        "OriginalItAux1", typeof(string), typeof(LocalizationService), new PropertyMetadata(null));

    private static readonly DependencyProperty OriginalItAux2Property = DependencyProperty.RegisterAttached(
        "OriginalItAux2", typeof(string), typeof(LocalizationService), new PropertyMetadata(null));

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
        IsEnglishGlobal = _language == "en";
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
        if (PhraseItToEn.TryGetValue(trimmed, out string? exact))
        {
            int leadLen = italianText.Length - italianText.TrimStart().Length;
            int trailLen = italianText.Length - italianText.TrimEnd().Length;
            string lead = leadLen > 0 ? italianText[..leadLen] : string.Empty;
            string trail = trailLen > 0 ? italianText[^trailLen..] : string.Empty;
            return lead + exact + trail;
        }

        string result = italianText;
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
    /// Walks the WPF Logical Tree (pure declared XAML element tree — NEVER touches ControlTemplate
    /// visual children!) and translates all non-data-bound static UI text, Runs, DataGrid headers
    /// and ToolTips losslessly between Italian and English.
    /// </summary>
    public void ApplyToVisualTree(DependencyObject? root)
    {
        if (root == null) return;
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        WalkLogical(root, visited);
    }

    private void WalkLogical(object node, HashSet<object> visited)
    {
        if (!visited.Add(node)) return;

        if (node is FrameworkElement fe)
        {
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
            if (!BindingOperations.IsDataBound(tb, TextBlock.TextProperty))
            {
                if (tb.Inlines.Count <= 1 && !string.IsNullOrWhiteSpace(tb.Text))
                {
                    string? orig = (string?)tb.GetValue(OriginalItTextProperty);
                    if (orig == null)
                    {
                        orig = tb.Text;
                        tb.SetValue(OriginalItTextProperty, orig);
                    }
                    tb.Text = IsEnglish ? TranslatePhrase(orig) : orig;
                }
                else if (tb.Inlines.Count > 1)
                {
                    foreach (var inline in tb.Inlines.ToList())
                    {
                        if (inline is Run run && !BindingOperations.IsDataBound(run, Run.TextProperty) && !string.IsNullOrWhiteSpace(run.Text))
                        {
                            string? origRun = (string?)run.GetValue(OriginalItTextProperty);
                            if (origRun == null)
                            {
                                origRun = run.Text;
                                run.SetValue(OriginalItTextProperty, origRun);
                            }
                            string targetText = IsEnglish ? TranslatePhrase(origRun) : origRun;
                            if (!string.Equals(run.Text, targetText, StringComparison.Ordinal))
                            {
                                run.Text = targetText;
                            }
                        }
                    }
                }
            }
            return;
        }

        if (node is ArcGaugeControl gauge)
        {
            TranslateDpString(gauge, ArcGaugeControl.TitleProperty, OriginalItTextProperty);
            TranslateDpString(gauge, ArcGaugeControl.SubTextProperty, OriginalItAux1Property);
            return;
        }

        if (node is HeaderedContentControl hcc)
        {
            if (!BindingOperations.IsDataBound(hcc, HeaderedContentControl.HeaderProperty) && hcc.Header is string hdrStr && !string.IsNullOrWhiteSpace(hdrStr))
            {
                string? origHdr = (string?)hcc.GetValue(OriginalItAux1Property);
                if (origHdr == null)
                {
                    origHdr = hdrStr;
                    hcc.SetValue(OriginalItAux1Property, origHdr);
                }
                hcc.Header = IsEnglish ? TranslatePhrase(origHdr) : origHdr;
            }
        }

        if (node is ContentControl cc && cc is not Window && cc is not HeaderedContentControl)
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
                return; // String-only ContentControl has no logical children to recurse into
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
            var children = new List<object>();
            foreach (object child in LogicalTreeHelper.GetChildren(dep))
            {
                if (child != null) children.Add(child);
            }
            foreach (object child in children)
            {
                WalkLogical(child, visited);
            }
        }
    }

    private void TranslateDpString(DependencyObject obj, DependencyProperty dp, DependencyProperty origStore)
    {
        if (BindingOperations.IsDataBound(obj, dp)) return;
        if (obj.GetValue(dp) is not string val || string.IsNullOrWhiteSpace(val)) return;
        string? orig = (string?)obj.GetValue(origStore);
        if (orig == null)
        {
            orig = val;
            obj.SetValue(origStore, orig);
        }
        obj.SetValue(dp, IsEnglish ? TranslatePhrase(orig) : orig);
    }

    private static readonly Dictionary<string, string> It = new(StringComparer.Ordinal)
    {
        ["NavHeader"] = "NAVIGAZIONE",
        ["NavControl"] = "⚡  Control Center",
        ["NavAutoTuner"] = "🎯  Auto-Tuner CO",
        ["NavHybrid"] = "🔥  Hybrid & Manual OC",
        ["NavBios"] = "🛠  BIOS & Profili",
        ["NavSystem"] = "🛡  Sistema, AI & WHEA",
        ["NavEnthusiast"] = "🧪  Enthusiast Lab (PRO)",
        ["NavDram"] = "🧬  DRAM OC Lab",
        ["NavGpu"] = "🎮  GPU Lab (AMD / NV)",
        ["NavSettings"] = "⚙   Impostazioni & Info",
        ["NavGuide"] = "📖  Guida Completa",

        ["EzSubtitle"] = "EZ Mode — Controlli rapidi e sicuri in 1 click (clicca 'Advanced Mode' in alto per tutte le funzioni esperte)",
        ["EzCardCpu"] = "⚡ PROCESSORE (CPU)",
        ["EzCardGpu"] = "🎮 SCHEDA VIDEO (GPU)",
        ["EzCardStab"] = "🛡 STABILITÀ SISTEMA",
        ["EzCardAdvisor"] = "🧬 SILICIO & DRAM",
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
        ["EzAdvisorBtn"] = "🎮 Apri GPU Lab",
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
        ["NvDisclaimerNote"] = "Supporto nativo NVML+NVAPI per NVIDIA GeForce GTX 1000 (Pascal), GTX 1600 / RTX 2000 (Turing), RTX 3000 (Ampere), RTX 4000 (Ada) e RTX 5000 (Blackwell). Nessun driver esterno richiesto!",
        ["HybridOffTitle"] = "HYBRID OC: SPENTO",
        ["HybridOffSub"] = "Clicca qui per attivare la gestione automatica Gaming / Heavy Load",
        ["HybridOnTitle"] = "HYBRID OC: ATTIVO (ON)",
        ["HybridOnSub"] = "Gestione dinamica attiva • Watchdog Termico e WHEA in protezione",
        ["AdvisorApplyFixBtn"] = "⚡ Applica Fix"
    };

    private static readonly Dictionary<string, string> En = new(StringComparer.Ordinal)
    {
        ["NavHeader"] = "NAVIGATION",
        ["NavControl"] = "⚡  Control Center",
        ["NavAutoTuner"] = "🎯  Auto-Tuner CO",
        ["NavHybrid"] = "🔥  Hybrid & Manual OC",
        ["NavBios"] = "🛠  BIOS & Profiles",
        ["NavSystem"] = "🛡  System, AI & WHEA",
        ["NavEnthusiast"] = "🧪  Enthusiast Lab (PRO)",
        ["NavDram"] = "🧬  DRAM OC Lab",
        ["NavGpu"] = "🎮  GPU Lab (AMD / NV)",
        ["NavSettings"] = "⚙   Settings & About",
        ["NavGuide"] = "📖  Complete Guide",

        ["EzSubtitle"] = "EZ Mode — Safe 1-click quick controls (click 'Advanced Mode' at top-right for all expert tabs)",
        ["EzCardCpu"] = "⚡ PROCESSOR (CPU)",
        ["EzCardGpu"] = "🎮 GRAPHICS CARD (GPU)",
        ["EzCardStab"] = "🛡 SYSTEM STABILITY",
        ["EzCardAdvisor"] = "🧬 SILICON & DRAM",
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
        ["EzAdvisorBtn"] = "🎮 Open GPU Lab",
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
        ["NvDisclaimerNote"] = "Native NVML+NVAPI support for NVIDIA GeForce GTX 1000 (Pascal), GTX 1600 / RTX 2000 (Turing), RTX 3000 (Ampere), RTX 4000 (Ada) & RTX 5000 (Blackwell). Zero external drivers needed!",
        ["HybridOffTitle"] = "HYBRID OC: OFF",
        ["HybridOffSub"] = "Click here to enable automatic Gaming / Heavy Load switching",
        ["HybridOnTitle"] = "HYBRID OC: ACTIVE (ON)",
        ["HybridOnSub"] = "Dynamic switching active • Thermal & WHEA Watchdog protecting CPU",
        ["AdvisorApplyFixBtn"] = "⚡ Apply Fix"
    };

    private static readonly Dictionary<string, string> PhraseItToEn = new(StringComparer.Ordinal)
    {
        // Window, Chrome & Banners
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
        ["ℹ Modalità Manual All-Core OC attiva: con frequenza e Vcore fissi il Curve Optimizer (CO) viene bypassato dall'hardware AMD. I tuoi valori CO restano salvati e tornano attivi non appena passi a PBO2 o Hybrid OC (fase P1)."] = "ℹ Manual All-Core OC active: with fixed clock & Vcore, AMD hardware bypasses Curve Optimizer (CO). Your CO values remain saved and resume as soon as you switch back to PBO2 or Hybrid OC (P1).",
        ["⚡ Applica Live (SMU)"] = "⚡ Apply Live (SMU)",
        ["Applica Live (SMU)"] = "Apply Live (SMU)",
        ["⚡ Applica"] = "⚡ Apply",
        ["↺ Ripristina Stock"] = "↺ Restore Stock",
        ["Ripristina Stock"] = "Restore Stock",
        ["💾 Salva Profilo"] = "💾 Save Profile",
        ["💾 Salva"] = "💾 Save",
        ["Salva Profilo"] = "Save Profile",
        ["CORE TOPOLOGY & CURVE OPTIMIZER PER-CORE"] = "CORE TOPOLOGY & PER-CORE CURVE OPTIMIZER",
        ["Regola i singoli core con - / + oppure avvia l'Auto-Tuner adattivo per trovare automaticamente il limite stabile."] = "Adjust individual cores with - / + or start the adaptive Auto-Tuner to automatically find the optimal limit.",
        ["CO Rapido Tutti i Core"] = "Quick All-Core CO",
        ["Applica Tutti"] = "Apply All",
        ["Applica CO Sugg."] = "Apply Suggested CO",
        ["🎯 Vai ad Auto-Tuner"] = "🎯 Go to Auto-Tuner",
        ["PROFILES TABLE"] = "PROFILES TABLE",
        ["1T-4T • ALL (GAME) • ALL (AVX2) • AUTO-TUNER • CUSTOM (salvati automaticamente)"] = "1T-4T • ALL (GAME) • ALL (AVX2) • AUTO-TUNER • CUSTOM (auto-saved)",
        ["⚡ Applica Profilo Selezionato (SMU Live)"] = "⚡ Apply Selected Profile (SMU Live)",
        ["↺ Reset"] = "↺ Reset",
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
        ["Analisi"] = "Analysis",
        ["Livello"] = "Level",
        ["Sugg"] = "Sugg",

        // Auto-Tuner CO
        ["AUTO-TUNER CURVE OPTIMIZER"] = "CURVE OPTIMIZER AUTO-TUNER",
        ["Scende a passi adattivi (-5 / -10) finché stabile, poi affina automaticamente su WHEA con margine 24/7."] = "Steps down adaptively (-5 / -10) while verifying real AVX2 IPC peak & zero Clock Stretching, with 24/7 WHEA margin.",
        ["▶  AVVIA AUTO-TUNER TUTTI I CORE"] = "▶  START ALL-CORE CO AUTO-TUNER",
        ["Arresta Diagnostica"] = "Stop Diagnostic",
        ["Carico di stress:"] = "Stress workload:",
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
        ["Un solo tasto, zero complicazioni: nei giochi usa PBO2 + Curve Optimizer per il massimo boost sui core principali; nei carichi pesanti passa automaticamente al target All-Core fresco e sicuro."] = "One switch, zero hassle: uses PBO2 + Curve Optimizer in games for max boost, and automatically switches to cool, safe All-Core OC under heavy multi-thread loads.",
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
        ["Preserva i CO certificati dall'Auto-Tuner, verifica i core in SMT (GamingSim + TransientBurst + AVX2), poi sale a step di 25/50 MHz fino a instabilità, torna indietro di -25 MHz, supera 2 conferme consecutive e aggiorna ALL (GAME), 1T-4T, 5T-8T e 9T-16T."] = "Preserves verified Auto-Tuner COs, validates cores in SMT, escalates in 25/50 MHz steps to instability, backs off -25 MHz, passes 2/2 confirmation checks, and updates ALL (GAME), 1T-4T, 5T-8T & 9T-16T.",
        ["🎮  AVVIA GAMING OC AUTO"] = "🎮  START GAMING OC AUTO",
        ["3. TARGET ALL-CORE ATTIVO (AGGIORNATO DALL'AUTO-TUNER)"] = "3. ACTIVE ALL-CORE TARGET (UPDATED BY AUTO-TUNER)",
        ["Frequenza Target All-Core / P2"] = "Target All-Core / P2 Frequency",
        ["Tensione Vcore Target"] = "Target Vcore Voltage",
        ["Applica All-Core OC"] = "Apply All-Core OC",
        ["Arresta"] = "Stop",
        ["SICURO"] = "SAFE",
        ["BILANCIATO"] = "BALANCED",
        ["PERFORMANCE"] = "PERFORMANCE",
        ["Step:"] = "Step:",
        ["Sec:"] = "Sec:",

        // Benchmark & Charts
        ["BENCHMARK SINGLE-CORE / MULTI-CORE (AVX2 + INTEGER)"] = "SINGLE-CORE / MULTI-CORE BENCHMARK (AVX2 + INTEGER)",
        ["▶ Avvia Benchmark"] = "▶ Run Benchmark",
        ["Imposta Baseline"] = "Set Baseline",
        ["Esporta Report .MD"] = "Export .MD Report",
        ["Durata (s):"] = "Duration (s):",
        ["Max Boost Rilevato"] = "Peak Boost Detected",
        ["Single-Core (1T)"] = "Single-Core (1T)",
        ["Δ Single-Core"] = "Δ Single-Core",
        ["Multi-Core (All)"] = "Multi-Core (All)",
        ["Δ Multi-Core"] = "Δ Multi-Core",
        ["Carico CPU (%)"] = "CPU Load (%)",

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
        ["I risultati dell'Auto-Tuner vengono salvati automaticamente. Attivando l'avvio automatico, il profilo salvato viene riapplicato al login di Windows senza prompt UAC (con protezione anti-crash in caso di riavvio anomalo)."] = "Auto-Tuner results are saved automatically. Enabling auto-startup re-applies your saved profile at Windows login with zero UAC prompts (protected by anti-bootloop crash guard).",
        ["Avvia ridotto a icona quando parte con Windows"] = "Start minimized when launching with Windows",
        ["Aggiorna WHEA"] = "Refresh WHEA",
        ["📦 Esporta Log Locale (.zip)"] = "📦 Export Local Log (.zip)",
        ["📦 Log Diagnostico"] = "📦 Diagnostic Log",
        ["📡 Invia Telemetria Ora"] = "📡 Send Telemetry Now",

        // AI & Cloud Fleet
        ["RYZENPILOT AI & CLOUD FLEET AUTOPILOT (100% ANONIMO)"] = "RYZENPILOT AI & CLOUD FLEET AUTOPILOT (100% ANONYMOUS)",
        ["SILICON QUALITY SCORE"] = "SILICON QUALITY SCORE",
        ["RISCHIO WHEA STIMATO (AI)"] = "ESTIMATED WHEA RISK (AI)",
        ["CAMPIONI ML LOCALI"] = "LOCAL ML SAMPLES",
        ["CAMPIONI CLOUD FLEET"] = "CLOUD FLEET SAMPLES",
        ["Appresi dai tuoi test"] = "Learned from your tests",
        ["Dati Bayesiani globali"] = "Global Bayesian priors",
        ["Regressione Logistica SGD"] = "SGD Logistic Regression",
        ["🎯 Applica Predizioni AI al Profilo"] = "🎯 Apply AI Predictions to Profile",
        ["☁ Scarica Priors Cloud Fleet"] = "☁ Sync Cloud Fleet Priors",
        ["⬆ Carica / Esporta Sessione Anonima"] = "⬆ Upload / Export Anonymous Session",
        ["Condividi automaticamente risultati anonimi dopo ogni test (Opt-In)"] = "Automatically share anonymous results after each test (Opt-In)",
        ["Connessione gestita automaticamente da RyzenPilot Cloud Fleet (HTTPS cifrato • zero dati personali)."] = "Connection managed automatically by RyzenPilot Cloud Fleet (encrypted HTTPS • zero personal data).",
        ["ANTEPRIMA TELEMETRIA ANONIMA (ZERO DATI PERSONALI)"] = "ANONYMOUS TELEMETRY PREVIEW (ZERO PERSONAL DATA)",

        // Enthusiast Lab
        ["⚠  ENTHUSIAST LAB — AREA SPERIMENTALE E FUNZIONI AVANZATE"] = "⚠  ENTHUSIAST LAB — EXPERIMENTAL & PRO FEATURES",
        ["DISCLAIMER OBBLIGATORIO DI SICUREZZA E RESPONSABILITÀ"] = "MANDATORY SAFETY & RESPONSIBILITY DISCLAIMER",
        ["Ho letto e compreso i rischi: accetto la piena responsabilità nell'utilizzo delle funzioni Enthusiast / Sperimentali."] = "I have read and understood the risks: I accept full responsibility for using Enthusiast / Experimental features.",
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
        ["Controllo live per banda frequenza × temperatura nativo per AMD Ryzen 9000 (Zen 5). Range sicuro rigido: -30..+30."] = "Native AMD Ryzen 9000 (Zen 5) live frequency × temperature band control. Strict safe range: -30..+30.",
        ["Banda Frequenza"] = "Frequency Band",
        ["Leggi SMU"] = "Read SMU",
        ["⚡ Applica SMU"] = "⚡ Apply SMU",
        ["Imposta frequenze mirate su CCD o singolo core fisico (entro i limiti di sicurezza RyzenSafetyEnvelope)."] = "Set targeted per-CCD or per-core frequencies (strictly clamped within RyzenSafetyEnvelope safety limits).",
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
        ["Sezione dedicata all'overclock e al tuning dei timing DDR4 (AM4) e DDR5 (AM5) con profili XMP, AMD EXPO, preset community (Buildzoid Easy A-Die/M-Die, Samsung B-Die, Hynix CJR/DJR, Micron Rev.E), Machine Learning adattivo e test stabilità + banda/latenza fuori dalla cache L3."] = "Dedicated DDR4 (AM4) and DDR5 (AM5) memory timing & overclocking lab with XMP, AMD EXPO, curated community presets, adaptive ML predictions, and out-of-L3 stability/bandwidth/latency testing.",
        ["Ho compreso i rischi dell'overclock DRAM e so come fare Clear CMOS in caso di mancato POST."] = "I understand DRAM overclocking risks and know how to Clear CMOS if POST fails.",
        ["🔓  Sblocca DRAM OC Lab"] = "🔓  Unlock DRAM OC Lab",
        ["🔍 Leggi Chip RAM (SPD)"] = "🔍 Read RAM Chip (SPD)",
        ["Apri Ryzen Master"] = "Open Ryzen Master",
        ["🔄 Riavvia nel BIOS UEFI"] = "🔄 Reboot to UEFI BIOS",
        ["ℹ I timing DDR4/DDR5 non possono essere cambiati a caldo mentre Windows usa la RAM (richiedono training AGESA al riavvio). Usa 'Riavvia nel BIOS UEFI' (o AMD Ryzen Master ufficiale) per applicarli in totale sicurezza senza rischiare corruzione NVRAM."] = "ℹ DDR4/DDR5 timings cannot be hot-changed while Windows is running (requires AGESA memory training on reboot). Use 'Reboot to UEFI BIOS' or AMD Ryzen Master to apply safely.",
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
        ["Alloca 128–256 MB (sempre >2× cache L3 X3D), pattern walking-bit + Banda GB/s & Latenza ns reali per addestrare la DRAM AI."] = "Allocates 128–256 MB (always >2× X3D L3 cache) with walking-bit patterns + real GB/s bandwidth & ns latency to train DRAM AI.",
        ["⚡ Avvia Test Stabilità"] = "⚡ Run Stability Test",
        ["SCHEDA TIMING DRAM & TENSIONI SICURE PRONTA PER IL BIOS / UEFI (AGGIORNATA IN TEMPO REALE)"] = "READY-TO-APPLY BIOS / UEFI DRAM TIMING & SAFE VOLTAGE SHEET (LIVE)",
        ["🚀  AM5 DDR5 NITRO MODE, MEMORY CONTEXT RESTORE (MCR+PDM) & tREFI TERMICO"] = "🚀  AM5 DDR5 NITRO MODE, MEMORY CONTEXT RESTORE (MCR+PDM) & THERMAL tREFI",
        ["BIOS MCR Enabled (Avvio Rapido)"] = "BIOS MCR Enabled (Fast Boot)",
        ["Temp RAM stimata (°C):"] = "Est. RAM Temp (°C):",
        ["⚡ Applica tREFI Sicuro"] = "⚡ Apply Safe tREFI",
        ["Velocità / FCLK:"] = "Speed / FCLK:",
        ["Primari (CL-RCD-RP-RAS):"] = "Primaries (CL-RCD-RP-RAS):",

        // GPU Lab (AMD + NVIDIA)
        ["🎮  GPU LAB — AMD RADEON (RX 6000–9000) & NVIDIA GEFORCE (GTX 1000–RTX 5000)"] = "🎮  GPU LAB — AMD RADEON (RX 6000–9000) & NVIDIA GEFORCE (GTX 1000–RTX 5000)",
        ["Sezione dedicata al monitoraggio e tuning sicuro per schede video AMD Radeon RX 6000 / 7000 / 9000 (ADLX/ADL Live + curva ventole interattiva + AI) e NVIDIA GeForce GTX 1000 Pascal → RTX 2000/3000/4000 → RTX 5000 Blackwell (NVML + NVAPI nativi senza driver esterni)."] = "Dedicated live monitoring & safe tuning lab for AMD Radeon RX 6000/7000/9000 (ADLX/ADL Live + interactive fan curve + AI) and NVIDIA GeForce GTX 1000 Pascal → RTX 2000/3000/4000 → RTX 5000 Blackwell (native NVML + NVAPI).",
        ["LIMITAZIONI HARDWARE & DISCLAIMER DI SICUREZZA"] = "HARDWARE LIMITATIONS & SAFETY DISCLAIMER",
        ["Ho compreso i rischi del tuning GPU e accetto la responsabilità nell'uso del GPU Lab."] = "I understand GPU tuning risks and accept responsibility for using GPU Lab.",
        ["🔓  Sblocca GPU Lab"] = "🔓  Unlock GPU Lab",
        ["🛡  NESSUNA GPU SUPPORTATA (AMD RX 6000–9000 / NVIDIA GTX 1000–RTX 5000) RILEVATA"] = "🛡  NO SUPPORTED GPU (AMD RX 6000–9000 / NVIDIA GTX 1000–RTX 5000) DETECTED",
        ["Nessun registro GPU è stato toccato. Il supporto resta disattivato in sicurezza fino al rilevamento di una GPU supportata."] = "No GPU registers were touched. Tuning stays safely disabled until a supported GPU is detected.",
        ["Architetture supportate in questa versione:"] = "Supported architectures in this release:",
        ["VOLTAGGIO (V/F)"] = "VOLTAGE (V/F)",
        ["VENTOLE & PASTA"] = "FANS & PASTE",
        ["VENTOLE"] = "FANS",
        ["🔄 Leggi Driver ADLX"] = "🔄 Sync from ADLX",
        ["VRAM Max Frequency (Target ADLX)"] = "VRAM Max Frequency (ADLX Target)",
        ["VRAM Fast Timing (Latenza Ridotta)"] = "VRAM Fast Timing (Lower Latency)",
        ["Zero-RPM Silenzioso"] = "Silent Zero-RPM",
        ["🛡 Game Crash Guard (Auto-Stabilizza su TDR 4101)"] = "🛡 Game Crash Guard (Auto-Stabilize on TDR 4101)",
        ["🧠 Calcola Gaming-Safe AI"] = "🧠 Compute Gaming-Safe AI",
        ["⚠ Mi è crashato (Insegna AI)"] = "⚠ It Crashed (Train AI)",
        ["⬇ Esporta Adrenalin (.xml)"] = "⬇ Export Adrenalin (.xml)",
        ["🍃 Silenziosa"] = "🍃 Quiet",
        ["⚖ Bilanciata"] = "⚖ Balanced",
        ["❄ Gaming"] = "❄ Gaming",
        ["🔒 Velocità Ventola Fissa:"] = "🔒 Fixed Fan Speed:",
        ["🔒 Ventola Fissa:"] = "🔒 Fixed Fan:",
        ["⬇ Scarica (1-Click)"] = "⬇ Download (1-Click)",
        ["📂 Sfoglia .exe"] = "📂 Browse .exe",
        ["🔥 Applica Live & Testa GPU (Addestra AI Auto)"] = "🔥 Apply Live & Test GPU (Auto-Train AI)",
        ["🤖 Auto-Tuner Undervolt GPU (-15 mV + Margine Gaming +30 mV)"] = "🤖 GPU Undervolt Auto-Tuner (-15 mV + Gaming Margin +30 mV)",

        // FPS & Bottleneck Advisor
        ["🚀  FPS & BOTTLENECK ADVISOR — ANALISI LIVE IN GIOCO"] = "🚀  FPS & BOTTLENECK ADVISOR — LIVE IN-GAME ANALYSIS",
        ["Scopre perché CPU o GPU non arrivano al 100% in gioco (Core singolo, RAM/L3, Downclock GPU, SAM/ReBAR, VBS)"] = "Finds why CPU or GPU isn't hitting 100% in-game (Single-Core, RAM/L3 stall, GPU Downclock, SAM/ReBAR, VBS)",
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
        ["STALL RAM/L3"] = "RAM/L3 STALL",
        ["THROTTLING"] = "THROTTLING",
        ["⚡ Applica Fix"] = "⚡ Apply Fix",

        // Settings, HUD, Updates & Backup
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
        ["GPU Edge & Hotspot Temp (°C)"] = "GPU Edge & Hotspot Temp (°C)",
        ["GPU Power TBP (W) & Ventole (RPM)"] = "GPU Power TBP (W) & Fans (RPM)",
        ["📊 FPS, Frametime & 1% Low Stutter Monitor (anti-cheat safe)"] = "📊 FPS, Frametime & 1% Low Stutter Monitor (anti-cheat safe)",
        ["⌨  SYSTEM TRAY & SCORCIATOIE GLOBALI IN GIOCO"] = "⌨  SYSTEM TRAY & IN-GAME GLOBAL HOTKEYS",
        ["Riduci nella System Tray di Windows alla chiusura (click destro sull'icona per cambiare profilo o uscire)"] = "Minimize to Windows System Tray on close (right-click tray icon to switch profile or exit)",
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
        ["ℹ  Tutte le preferenze dell'overlay e gli aggiornamenti vengono salvati automaticamente in _settings.json. L'aggiornamento automatico verifica lo ZIP, aggiorna i file mantenendo tutti i tuoi profili CO/OC salvati e riavvia RyzenTuner da solo."] = "ℹ  All overlay preferences and updates are saved automatically in _settings.json. Auto-Update verifies SHA-256 checksums, preserves all your saved CO/OC profiles, and restarts RyzenTuner automatically.",

        // Guide & About
        ["🌐 Apri Guida Completa nel Browser"] = "🌐 Open Complete Guide in Browser",
        ["Spiegata in italiano semplice anche se parti da zero: cosa significa ogni sigla, cosa fa ogni pulsante e da dove conviene iniziare. Clicca qualsiasi screenshot per ingrandirlo a schermo intero!"] = "Plain-language beginner guide explaining every metric, button, and where to start safely. Click any screenshot to zoom full-screen!",
        ["🚀  PARTI DA ZERO: I PRIMI 10 MINUTI (SICURO AL 100%)"] = "🚀  START FROM SCRATCH: FIRST 10 MINUTES (100% SAFE)",
        ["💡 ZERO RISCHI: premere 'Ripristina Stock' (o riavviare il PC senza Avvio Automatico) riporta tutto immediatamente ai valori di fabbrica!"] = "💡 ZERO RISK: clicking 'Restore Stock' (or rebooting without Auto-Startup) immediately restores factory defaults!",
        ["❓  DOMANDE FREQUENTI (NIENTE PANICO!)"] = "❓  FREQUENTLY ASKED QUESTIONS (FAQ)",
        ["🌐 Apri Repository GitHub (Hypekagest/RyzenTuner)"] = "🌐 Open GitHub Repository (Hypekagest/RyzenTuner)",
        ["Creato e sviluppato da Hypekagest © 2026"] = "Created and developed by Hypekagest © 2026",
        ["Copyright © 2026 Hypekagest — Tutti i diritti riservati."] = "Copyright © 2026 Hypekagest — All rights reserved.",
        ["⚠ AVVISO LEGALE — VIETATA LA DISTRIBUZIONE SENZA CONSENSO"] = "⚠ LEGAL NOTICE — DISTRIBUTION WITHOUT CONSENT IS PROHIBITED",
        ["Questo software, il codice sorgente, l'interfaccia e la grafica sono proprietà esclusiva di Hypekagest. È severamente vietata la copia, riproduzione, modifica, rivendita o distribuzione a terzi senza il consenso scritto dell'autore Hypekagest."] = "This software, source code, UI and graphics are exclusive property of Hypekagest. Copying, modifying, reselling or redistributing without written permission from the author is prohibited.",

        // ToolTips
        ["Azzera picchi sessione (Vdroop, Clock Stretch, Tctl, Vcore Min/Max)"] = "Reset session peaks (Vdroop, Clock Stretch, Tctl, Vcore Min/Max)",
        ["Blocca GPU Lab"] = "Lock GPU Lab",
        ["Blocca sezione"] = "Lock section",
        ["Clicca per ingrandire a schermo intero"] = "Click to zoom full-screen",
        ["Crea un nuovo profilo GPU dai valori correnti"] = "Create a new GPU profile from current values",
        ["Durata test in secondi (15..300)"] = "Test duration in seconds (15..300)",
        ["Elimina il profilo GPU selezionato"] = "Delete selected GPU profile",
        ["Elimina profilo GPU selezionato"] = "Delete selected GPU profile",
        ["Salva tutte le impostazioni GPU (clock, voltaggio, Zero-RPM, ventole) nel profilo selezionato"] = "Save all GPU settings (clocks, voltage, Zero-RPM, fans) into selected profile",
        ["Mostra FPS reali, 1% Low e temperature sopra i giochi"] = "Show live FPS, 1% Low and temperatures on top of games",
        ["Se un gioco o il driver GPU crasha, stabilizza tutto automaticamente"] = "Automatically stabilizes settings if a game or GPU driver crashes",
        ["Mantiene attivo il monitoraggio in background senza ingombrare"] = "Keeps background monitoring running cleanly in system tray",
        ["Riporta immediatamente CPU e GPU ai valori sicuri di fabbrica"] = "Immediately resets both CPU and GPU to safe factory defaults",
        ["Su RDNA 2/3 il Target mV sposta la curva V/F verso il basso; il sensore Live PMFW varia dinamicamente a gradini col carico."] = "On RDNA 2/3 Target mV shifts the V/F curve down; the live PMFW sensor steps dynamically with load.",

        // Top Arc Gauges, Live Charts & Expanders
        ["WHEA (14 GG)"] = "WHEA (14 DAYS)",
        ["Media Core"] = "Avg Core",
        ["FREQUENZA CPU LIVE (60s)"] = "LIVE CPU FREQUENCY (60s)",
        ["CARICO CPU LIVE (60s)"] = "LIVE CPU LOAD (60s)",
        ["VDROOP & TEMP LIVE (60s)"] = "LIVE VDROOP & TEMP (60s)",
        ["Media"] = "Avg",
        ["Picco"] = "Peak",
        ["Carico"] = "Load",
        ["⚙ Tool Esterno (y-cruncher / Prime95)"] = "⚙ External Tool (y-cruncher / Prime95)",
        ["⚙ Impostazioni avanzate Hybrid OC (opzionale)"] = "⚙ Hybrid OC Advanced Settings (optional)",
        ["Preset rapidi:"] = "Quick presets:",
        ["Vcore Sicuro (V)"] = "Safe Vcore (V)",
        ["🧬 Ricalcola Timing RAM (tRFC/tFAW + 1:1)"] = "🧬 Recalculate RAM Timings (tRFC/tFAW + 1:1)",
        ["🧹 Riduci Priorità App Background"] = "🧹 Lower Background App Priority",
        ["🩺 Controlla Salute X3D"] = "🩺 Check X3D Health",
        ["🚀 Apri Ryzen Master"] = "🚀 Open Ryzen Master",
        ["(Media"] = "(Avg",
        [" (Media "] = " (Avg ",
        ["(Media "] = "(Avg ",

        // Complete Guide headings & paragraphs
        ["📖  GUIDA COMPLETA PER PRINCIPIANTI — RYZENTUNER v5.1.46"] = "📖  COMPLETE BEGINNER GUIDE — RYZENTUNER v5.1.46",
        ["2. AUTO-TUNER CO (TROVA DA SOLO L'UNDERVOLT PER OGNI CORE)"] = "2. AUTO-TUNER CO (AUTOMATIC PER-CORE UNDERVOLT)",
        ["4. BENCHMARK & GRAFICI, BIOS/PROFILI, PAWNIO/WHEA & RYZENPILOT AI"] = "4. BENCHMARK & CHARTS, BIOS/PROFILES, PAWNIO/WHEA & RYZENPILOT AI",
        ["5. ENTHUSIAST LAB (STRUMENTI AVANZATI FILTRATI PER LA TUA CPU)"] = "5. ENTHUSIAST LAB (ADVANCED TOOLS FILTERED FOR YOUR CPU)",
        ["6. DRAM OC LAB, RADEON GPU LAB (ADLX LIVE) & IMPOSTAZIONI HUD / AUTO-UPDATE"] = "6. DRAM OC LAB, GPU LAB (ADLX/NVML LIVE) & HUD SETTINGS / AUTO-UPDATE",
        ["2. Ottimizza la CPU in automatico: apri '🎯 Auto-Tuner CO' → lascia GamingSim → clicca 'Avvia Auto-Tuner CO'. Trova da solo l'undervolt migliore per ogni core (meno calore, più FPS) e salva 'Auto-Tuner Profile'."] = "2. Auto-tune your CPU: open '🎯 Auto-Tuner CO' → keep GamingSim → click 'Start All-Core CO Auto-Tuner'. It finds the optimal undervolt for every core (lower temps, higher FPS) and saves 'Auto-Tuner Profile'.",
        ["3. Overclock Gaming (opzionale): vai in '🔥 Hybrid & Manual OC' → 'Gaming OC Auto' oppure accendi l'interruttore 'Hybrid OC ON' (passa da solo tra gaming e lavori pesanti)."] = "3. Gaming Overclock (optional): go to '🔥 Hybrid & Manual OC' → 'Gaming OC Auto' or flip the 'Hybrid OC ON' switch (auto-switches between gaming and heavy loads).",
        ["4. Ottimizza GPU AMD Radeon (solo RX 6000/7000/9000): apri '🎮 Radeon GPU Lab' → 'Calcola Sweet-Spot RDNA AI' → 'Applica Live (ADLX Verificato)'."] = "4. Optimize GPU (AMD RX 6000–9000 & NVIDIA GTX 1000–RTX 5000): open '🎮 GPU Lab' → pick your profile or AI Sweet-Spot → click 'Apply Live'.",
        ["5. Overlay in gioco (opzionale): apri '⚙ Impostazioni & HUD' → attiva il Micro-HUD Always-On-Top e spunta solo i numeri che vuoi vedere."] = "5. In-game overlay (optional): open '⚙ Settings & HUD' → enable the Always-On-Top Micro-HUD and check only the metrics you want to see.",
        ["• 6 Indicatori Circolari (sempre visibili): Clock Picco (velocità max istantanea), Carico CPU (0–100%), Temp Tctl (calore reale CPU), Vcore/VID (tensione), PPT (Watt consumati) e WHEA 14 GG (0 = sistema sano)."] = "• 6 Circular Gauges (always visible): Peak Clock (instant max frequency), CPU Load (0–100%), Tctl Temp (real CPU temp), Vcore/VID (voltage), PPT (power draw) and WHEA 14 Days (0 = healthy).",
        ["• Barra Pro Telemetry: mostra Vdroop + VRM LLC (mΩ), Clock Stretching %, Bottleneck Limiter (cosa frena la CPU ora: Libero / PPT / TDC / EDC / Termico), VSoC & Infinity Fabric 1:1, Margine Termico ed Efficienza MHz/W (↺ azzera i picchi)."] = "• Pro Telemetry Strip: shows Vdroop + VRM LLC (mΩ), Clock Stretching %, Bottleneck Limiter (what limits the CPU right now: Free / PPT / TDC / EDC / Thermal), VSoC & Infinity Fabric 1:1, Thermal Headroom and MHz/W Efficiency (↺ resets peaks).",
        ["• Control Center: scegli tra Eco/Stock, PBO2 + CO (consigliata), Hybrid OC o Manual OC; ogni card mostra il singolo core con stelle CPPC (★ Gold = migliori), pulsanti -/+ per il CO e Tabella Profili Hydra (1T-4T, ALL GAME, AUTO-TUNER, CUSTOM) da attivare in 1 click."] = "• Control Center: choose Eco/Stock, PBO2 + CO (recommended), Hybrid OC or Manual OC; each card shows a physical core with CPPC stars (★ Gold = best), -/+ CO buttons and the Profiles Table (1T-4T, ALL GAME, AUTO-TUNER, CUSTOM) with 1-click Apply.",
        ["• Cosa fa: prova automaticamente a togliere corrente a un core alla volta (-5, -10, -15... fino a -30) testandone la stabilità con GamingSim (default ideale per videogiochi) o DCFR Idle (per crash a basso carico sul desktop)."] = "• What it does: automatically lowers voltage curve one core at a time (-5, -10, -15... down to -30) while verifying stability and real AVX2 IPC peak with GamingSim (gaming default) or DCFR Idle (light-load stability).",
        ["• Sicurezza: usa l'IPC Guard per fermarsi prima di perdere prestazioni reali e salva automaticamente il risultato in 'Auto-Tuner Profile' (e poi 2, 3...) senza sovrascrivere i profili precedenti."] = "• Safety: uses the Performance-First IPC Guard to stop before any Clock Stretching and saves automatically to 'Auto-Tuner Profile' (2, 3...) without overwriting prior profiles.",
        ["• Hybrid OC (tasto ON/OFF): usa PBO2 quando giochi e passa automaticamente ad All-Core OC controllato quando fai lavori pesanti su tutti i core."] = "• Hybrid OC (ON/OFF switch): uses PBO2 while gaming and automatically switches to cool, controlled All-Core OC under heavy all-core workloads.",
        ["• Auto-Tuner All-Core OC & Gaming OC Auto: salgono a step di 25 o 50 MHz con Pre-Crash Guard (intercetta WHEA-19, micro-freeze e Clock Stretching prima del BSOD), tornano indietro di -25 MHz con doppia verifica 2/2 e usano il salvataggio automatico anti-crash per riprendere da soli se il PC si riavvia!"] = "• All-Core OC & Gaming OC Auto-Tuners: step up by 25 or 50 MHz with Pre-Crash Guard (catches WHEA-19, micro-freezes and Clock Stretching before BSOD), back off -25 MHz with 2/2 double verification and auto-resume cleanly after any reboot.",
        ["• Benchmark & Grafici: misura punteggio Single-Core/Multi-Core prima e dopo (Delta %) + 3 grafici live 60s (Clock, Carico, Vdroop & Temp)."] = "• Benchmark & Charts: measures Single-Core/Multi-Core score before & after (Delta %) + 3 live 60s charts (Clock, Load, Vdroop & Temp).",
        ["• BIOS & Profili: salva/esporta profili .json e genera una Guida BIOS testuale (.txt) da ricopiare nel BIOS se vuoi rendere permanenti le impostazioni."] = "• BIOS & Profiles: save/export .json profiles and generate a step-by-step BIOS Guide (.txt) if you want permanent motherboard BIOS settings.",
        ["• PawnIO, Power & WHEA: installa PawnIO in 1 click, attiva l'Avvio Automatico con protezione anti-bootloop, cambia piano energetico Windows e controlla gli errori WHEA per singolo core."] = "• PawnIO, Power & WHEA: install PawnIO in 1 click, enable Windows Startup with anti-bootloop protection, switch Power Plans and inspect per-core WHEA errors.",
        ["• RyzenPilot AI & Cloud: Machine Learning locale che impara dai tuoi test, calcola il Silicon Score (0–100) e si aggiorna con statistiche anonime della community."] = "• RyzenPilot AI & Cloud: local Machine Learning that learns from your tests, calculates Silicon Score (0–100) and syncs anonymous community fleet priors.",
        ["• Mostra SOLO i moduli supportati dal tuo processore (es. Zen 5 Curve Shaper solo su Ryzen 9000, CCD1 solo su Ryzen 9 dual-CCD, iGPU solo dove presente)."] = "• Shows ONLY modules supported by your exact CPU (e.g. Zen 5 Curve Shaper only on Ryzen 9000, CCD1 only on dual-CCD Ryzen 9, iGPU only where present).",
        ["• Include: BIOS/SMU Live Sync (legge i CO dal BIOS), VRM/LLC Advisor 10s (ti dice se il livello LLC è giusto), RAM IMC Analyzer (verifica 1:1 SYNC), Curva V/F Interattiva, DCFR Idle Tester, App-Aware Switcher (cambia profilo da solo quando apri un gioco) e Silicon Certificate PNG con firma SHA-256."] = "• Includes: BIOS/SMU Live Sync (reads BIOS COs), 10s VRM/LLC Advisor, RAM IMC Analyzer (verifies 1:1 SYNC), Interactive V/F Curve, DCFR Idle Tester, App-Aware Switcher and SHA-256 signed Silicon Certificate PNG.",
        ["• DRAM OC Lab: clicca 'Leggi Chip RAM (SPD)' per scoprire marca e chip delle tue RAM; confronta il Preset Consigliato (a destra) con l'Editor Manuale BIOS completo (a sinistra) e testa stabilità/latenza (tensioni sempre protette ≤ 1.42V DDR4 / ≤ 1.40V DDR5)."] = "• DRAM OC Lab: click 'Read RAM Chip (SPD)' to identify your memory die; compare the Recommended Preset (right) with the full BIOS Manual Editor (left) and verify stability/latency (safe voltage caps ≤ 1.42V DDR4 / ≤ 1.40V DDR5).",
        ["• Radeon GPU Lab (SOLO AMD RX 6000 / 7000 / 9000): controlla dal vivo via AMD ADLX frequenze Core/VRAM, Voltaggio, Power Limit, Fast Timing, Salute Pasta Termica ΔT, curva ventole trascinando direttamente i 5 pallini sul grafico oppure l'unico slider Velocità Ventola Fissa, più Auto-Tuner GPU con Superposition/FurMark/Heaven."] = "• GPU Lab (AMD RX 6000–9000 & NVIDIA GTX 1000–RTX 5000): live control over Core/VRAM clocks, Voltage/Offset, Power Limit, Fast Timing, Thermal Paste ΔT Health, interactive 5-point fan curve or fixed fan slider, named GPU profiles and automated GPU stress tuning.",
        ["• Impostazioni & HUD + Auto-Updater: attiva l'overlay Always-On-Top (orizzontale o verticale stile Radeon Metrics) scegliendo ogni singola metrica CPU/GPU, e gestisci gli aggiornamenti automatici 1-click da GitHub Releases senza perdere mai i tuoi profili."] = "• Settings & HUD + Auto-Updater: toggle the Always-On-Top overlay (horizontal or vertical Radeon Metrics style) choosing every CPU/GPU metric, and manage 1-click SHA-256 verified updates from GitHub Releases without ever losing profiles.",
        ["• PBO2: il turbo automatico intelligente di AMD. 'PBO2 + CO' è la modalità migliore e più sicura per giocare."] = "• PBO2: AMD's intelligent automatic boost. 'PBO2 + CO' is the safest and best mode for gaming.",
        ["• Undervolt / Curve Optimizer (CO): dai alla CPU la stessa (o più) velocità con MENO corrente → PC più fresco, silenzioso e veloce. Un numero negativo (es. -20, -30) significa 'meno corrente'."] = "• Undervolt / Curve Optimizer (CO): gives the CPU the same (or higher) speed with LESS voltage → cooler, quieter and faster PC. Negative values (e.g. -15, -25) mean lower voltage.",
        ["• PPT / TDC / EDC: i 3 limiti di potenza della CPU (PPT = Watt max, TDC = Ampere continui, EDC = picco Ampere)."] = "• PPT / TDC / EDC: the 3 CPU power limits (PPT = max Watts, TDC = sustained Amps, EDC = peak Amps).",
        ["• Vcore / VID / Vdroop / VRM LLC: VID è la tensione richiesta dalla CPU, Vcore è quella reale. La differenza sotto carico è il Vdroop (15–45 mV è sano e normale). VRM sono i circuiti della scheda madre, LLC regola quanto scende il voltaggio."] = "• Vcore / VID / Vdroop / VRM LLC: VID is requested voltage, Vcore is actual voltage. The drop under load is Vdroop (15–45 mV is healthy). VRM powers the CPU; LLC tunes voltage droop.",
        ["• WHEA (ID 18/19) & Clock Stretching: WHEA segnala un errore di calcolo di un core (undervolt troppo spinto: basta tornare indietro di 1 step). Clock Stretching succede quando la CPU sembra veloce ma lavora a vuoto per poca corrente."] = "• WHEA (ID 18/19) & Clock Stretching: WHEA indicates a core hardware error (too much undervolt — step back). Clock Stretching happens when clocks look high but real IPC drops due to too little voltage.",
        ["• XMP / EXPO, FCLK 1:1 & Timing RAM: XMP/EXPO è il profilo veloce di fabbrica della RAM nel BIOS. FCLK 1:1 sincronizza RAM e CPU per latenza minima. I timing (tCL, tRFC, tFAW...) sono i tempi di attesa della memoria."] = "• XMP / EXPO, FCLK 1:1 & RAM Timings: XMP/EXPO is your RAM's rated BIOS speed profile. FCLK 1:1 keeps RAM and Infinity Fabric synchronized for lowest latency. Timings (tCL, tRFC, tFAW...) control memory access latency.",
        ["• Hotspot ΔT, Zero-RPM & TDR 4101 (GPU): ΔT è la differenza tra temperatura media GPU (Edge) e punto più caldo (Hotspot): sotto 20°C pasta sana, sopra 28°C possibile pasta secca. Zero-RPM ferma le ventole sul desktop (0 rumore). TDR è il riavvio automatico del driver video se l'OC GPU è instabile."] = "• Hotspot ΔT, Zero-RPM & TDR 4101 (GPU): ΔT is the gap between Edge and Hotspot temp (< 20°C healthy paste, > 28°C possible dry paste). Zero-RPM stops fans at idle. TDR 4101 is Windows resetting an unstable GPU driver.",
        ["• PawnIO, ADLX & Clear CMOS: PawnIO (Microsoft-signed) controlla la CPU senza WinRing0; ADLX (ufficiale AMD) controlla le GPU Radeon; Clear CMOS è il tasto/batteria sulla scheda madre per azzerare il BIOS se sbagli un timing RAM."] = "• PawnIO, ADLX & Clear CMOS: PawnIO (Microsoft-signed) communicates with CPU safely without WinRing0; ADLX/NVML control AMD/NVIDIA GPUs; Clear CMOS resets motherboard BIOS if a manual RAM timing fails to POST.",
        ["• 'Il PC si è riavviato durante un test: ho rotto qualcosa?' → NO! Le protezioni AMD bloccano prima di qualsiasi danno; al riavvio RyzenTuner ripristina l'ultimo step stabile."] = "• 'My PC rebooted during a test — did I break anything?' → NO! AMD hardware protections trip long before damage; on reboot RyzenTuner restores the last stable step.",
        ["• 'Aggiornando RyzenTuner perdo i profili salvati?' → MAI! Profili CO/OC, AI e impostazioni HUD vivono in %LOCALAPPDATA%\\RyzenTuner\\Profiles e restano sempre intatti."] = "• 'Will updating RyzenTuner erase my saved profiles?' → NEVER! All CO/OC, GPU, AI and HUD profiles live in %LOCALAPPDATA%\\RyzenTuner\\Profiles and stay intact.",
        ["• 'La VRAM GPU sul desktop segna meno di 2150 MHz: funziona?' → SÌ! Sul desktop risparmia energia; verifica nel banner verde ADLX e sotto carico 3D/gioco salirà subito al target."] = "• 'Why is GPU VRAM clock lower on desktop than my target?' → Normal power saving! Under 3D/gaming load it immediately boosts to your configured target.",
        ["• 'Le ventole GPU segnano 0 RPM (Zero-RPM): sono rotte?' → NO! È la modalità silenziosa in idle; usa lo slider 'Velocità Ventola Fissa' se vuoi farle girare subito."] = "• 'GPU fans show 0 RPM (Zero-RPM): are they broken?' → NO! That is silent idle mode; uncheck Silent Zero-RPM or use Fixed Fan Speed to spin them continuously.",
        ["• Sebbene RyzenTuner mantenga SEMPRE attivi i limiti rigidi RyzenSafetyEnvelope (protezione Vcore max, protezione 3D V-Cache X3D e Zero-WinRing0 via PawnIO), l'overclock e l'undervolt restano sotto la completa responsabilità dell'utente e possono invalidare la garanzia del produttore."] = "• While RyzenTuner ALWAYS enforces strict RyzenSafetyEnvelope hardware caps (max Vcore, 3D V-Cache X3D protection and Zero-WinRing0 via PawnIO), overclocking and undervolting remain at your own risk.",
        ["• Le modifiche live via SMU (Curve Shaper, OC per-CCD/per-Core, iGPU CO) possono causare freeze, BSOD o riavvii improvvisi se spinte oltre il limite del proprio silicio."] = "• Live SMU adjustments (Curve Shaper, per-CCD/per-Core OC, iGPU CO) may cause freezes, BSODs or reboots if pushed beyond your silicon's margin.",
        ["• Nessuna modifica Enthusiast viene scritta permanentemente nel BIOS: un riavvio completo ripristina sempre le impostazioni BIOS sicure."] = "• No Enthusiast tweak is written permanently to BIOS: a full reboot always restores safe BIOS defaults.",
        ["• Timing troppo stretti possono impedire il POST (richiedendo un Clear CMOS sulla scheda madre) o causare errori silenziosi in memoria / corruzione file di sistema se non verificati."] = "• Overly tight memory timings may prevent POST (requiring a motherboard Clear CMOS) or cause silent memory errors if not stability-tested.",
        ["• Tutte le schede BIOS generate rispettano limiti termici daily conservativi senza ventola RAM dedicata (DDR4 ≤ 1.42V, AM4 VSoC ≤ 1.15V; DDR5 ≤ 1.40V, AM5 VSoC ≤ 1.25V). Testa sempre la stabilità prima dell'uso quotidiano."] = "• All generated BIOS sheets respect conservative daily voltage limits without dedicated RAM airflow (DDR4 ≤ 1.42V, AM4 VSoC ≤ 1.15V; DDR5 ≤ 1.40V, AM5 VSoC ≤ 1.25V). Always test stability before daily use.",
        ["• Supporto nativo per AMD Radeon RX 6000 / 7000 / 9000 (RDNA 2/3/4) e NVIDIA GeForce GTX 1000 / GTX 1600 / RTX 2000 / 3000 / 4000 / 5000. GPU integrate o legacy precedenti non vengono mai modificate."] = "• Native support for AMD Radeon RX 6000 / 7000 / 9000 (RDNA 2/3/4) and NVIDIA GeForce GTX 1000 / GTX 1600 / RTX 2000 / 3000 / 4000 / 5000. Integrated or legacy GPUs are never modified.",
        ["• Ogni profilo applica limiti rigidi di frequenza, voltaggio, Power Limit e pavimento ventole minimo di sicurezza; in caso di crash driver (TDR 4101) il profilo salvato torna automaticamente a default."] = "• Every profile enforces strict frequency, voltage, power limit and minimum fan safety floors; on driver crash (TDR 4101) saved settings automatically revert to stock.",

        // View 13 & HUD: Stuttermeter ETW Flight-Recorder (Clean-Room Dashcam)
        ["⚡ Stuttermeter Live HUD (Hitch & Causa Probabile — opzionale)"] = "⚡ Live Stuttermeter HUD (Hitch & Probable Cause — optional)",
        ["⚡  STUTTERMETER — FLIGHT-RECORDER ETW (280ms DASHCAM)"] = "⚡  STUTTERMETER — ETW FLIGHT RECORDER (280ms DASHCAM)",
        ["Ring-buffer 262.144×64B zero-alloc + flush 100ms + VBlank Hz dinamico: congela −250/+30 ms e correla DPC/ISR (.sys), CSwitch (.exe), D3D12 PSO, Hardware SMI, VRAM, Disk I/O, DWM ID24 e Audio Ch.20."] = "Zero-alloc 262,144×64B ring + 100ms active flush + dynamic VBlank Hz: freezes −250/+30 ms and correlates DPC/ISR (.sys), CSwitch (.exe), D3D12 PSO, Hardware SMI, VRAM, Disk I/O, DWM ID24 & Audio Ch.20.",
        ["💾 Esporta JSON"] = "💾 Export JSON",
        ["🗑 Pulisci"] = "🗑 Clear",
        ["Attiva Dashcam ETW Stuttermeter (sempre armata, zero GC)"] = "Enable Stuttermeter ETW Dashcam (always armed, zero GC)",
        ["Mostra pill Stuttermeter nell'Overlay HUD in gioco"] = "Show Stuttermeter pill in Gaming HUD Overlay",
        ["HITCH RILEVATI"] = "HITCHES DETECTED",
        ["SPIKE PEGGIORE"] = "WORST SPIKE",
        ["ULTIMA CAUSA PROBABILE"] = "LAST PROBABLE CAUSE",
        ["BUFFER DASHCAM ETW"] = "ETW DASHCAM BUFFER",

        // View 14: Auto Game-Boost & Per-Game Profiles (v5.1.46)
        ["⚡  AUTO GAME-BOOST ENGINE (NO-INJECTION • APP BACKGROUND & TIMER OS)"] = "⚡  AUTO GAME-BOOST ENGINE (NO-INJECTION • BACKGROUND APPS & OS TIMER)",
        ["🧹 Pulisci Standby RAM Ora"] = "🧹 Purge Standby RAM Now",
        ["TIMER OS WINDOWS"] = "WINDOWS OS TIMER",
        ["0.50 ms attivo solo in gioco"] = "0.50 ms active only while gaming",
        ["RAM DISPONIBILE (STANDBY GUARD)"] = "AVAILABLE RAM (STANDBY GUARD)",
        ["APP BACKGROUND CONFINATE"] = "RESTRAINED BACKGROUND APPS",
        ["ULTIMA PULIZIA RAM"] = "LAST RAM PURGE",
        ["Attiva Switch Automatico Per-Gioco (CPU + GPU + Game-Boost)"] = "Enable Auto Per-Game Switching (CPU + GPU + Game-Boost)",
        ["Abilita Auto Game-Boost quando parte un gioco"] = "Enable Auto Game-Boost when a game starts",
        ["Timer Resolution 0.5 ms in gioco (ripristino automatico all'uscita)"] = "0.5 ms Timer Resolution in-game (auto-restored on exit)",
        ["Background Restraint (Browser, Discord, Launcher → BelowNormal + ultimi core/CCD1)"] = "Background Restraint (Browser, Discord, Launchers → BelowNormal + tail cores/CCD1)",
        ["Proteggi app Streaming (non limitare OBS / Streamlabs)"] = "Protect Streaming apps (never restrain OBS / Streamlabs)",
        ["Pulizia automatica Standby RAM (ISLC) sotto"] = "Auto Standby RAM Purge (ISLC) below",
        ["Sincronizza Profilo GPU (AMD / NVIDIA) + Ventole all'avvio del gioco"] = "Sync GPU Profile (AMD / NVIDIA) + Fans on game launch",
        ["Ripristina automaticamente Profilo GPU Desktop alla chiusura del gioco"] = "Auto-restore Desktop GPU Profile when game closes",
        ["Profilo GPU Desktop (vuoto = pre-gioco):"] = "Desktop GPU Profile (empty = pre-game):",
        ["Auto Piano Prestazioni Elevate in gioco"] = "Auto High Performance Power Plan in-game",
        ["🎮  PROFILI PER-GIOCO COMPLETI (CPU + GPU + HYBRID OC + GAME-BOOST)"] = "🎮  FULL PER-GAME PROFILES (CPU + GPU + HYBRID OC + GAME-BOOST)",
        ["Ogni gioco può avere il proprio profilo CPU, profilo GPU salvato, Hybrid OC dinamico e Game-Boost. Tutto torna automaticamente a Desktop alla chiusura."] = "Each game can bind its own CPU profile, saved GPU profile, dynamic Hybrid OC and Game-Boost. Everything restores cleanly on exit.",
        ["🔍 Scansiona Giochi (Steam / Epic / Battle.net)"] = "🔍 Scan Installed Games (Steam / Epic / Battle.net)",
        ["📂 Aggiungi .exe..."] = "📂 Add .exe...",
        ["💾 Salva Regole"] = "💾 Save Rules",
        ["📦 Giochi installati rilevati sul PC (1-click per aggiungerli ai Profili Per-Gioco):"] = "📦 Installed games detected on this PC (1-click import to Per-Game Profiles):",
        ["➕ Importa Tutti i Nuovi"] = "➕ Import All New",
        ["➕ Importa"] = "➕ Import",
        ["➕ Aggiungi Regola"] = "➕ Add Rule",
        ["🛡  AUDIT & OTTIMIZZAZIONE WINDOWS GAMING (100% REVERSIBILE CON BACKUP)"] = "🛡  WINDOWS GAMING OS AUDIT & OPTIMIZATION (100% REVERSIBLE)",
        ["Solo parametri Windows reali e documentati (MMCSS, Game Mode, MPO multi-monitor, HAGS, Power Plan). Ogni modifica salva un backup originale."] = "Only real, documented Windows gaming parameters (MMCSS, Game Mode, MPO multi-monitor, HAGS, Power Plan). Every tweak backs up original values.",
        ["🔄 Ricontrolla OS"] = "🔄 Re-Audit OS",
        ["⚡ Applica"] = "⚡ Apply",
        ["↩ Ripristina"] = "↩ Restore",
        ["Gioco / App"] = "Game / App",
        ["Processo (.exe)"] = "Process (.exe)",
        ["Profilo CPU"] = "CPU Profile",
        ["Profilo GPU"] = "GPU Profile",
        ["🧬  MONITOR VRAM SPILLOVER (PCIe) & VRAM PERFORMANCE-FIRST TUNER"] = "🧬  VRAM SPILLOVER MONITOR (PCIe) & PERFORMANCE-FIRST VRAM TUNER",
        ["🧪 Avvia VRAM Performance-First Tuner"] = "🧪 Start Performance-First VRAM Tuner",
        ["📊  CONFRONTO A/B IN-GAME REALE (PRIMA vs DOPO — ETW PRESENTMON)"] = "📊  REAL IN-GAME A/B BENCHMARK (BEFORE vs AFTER — ETW PRESENTMON)",
        ["Durata:"] = "Duration:",
        ["🔴 Registra A (Prima)"] = "🔴 Record A (Before)",
        ["🟢 Registra B (Dopo)"] = "🟢 Record B (After)",
        ["⏹ Ferma & Salva"] = "⏹ Stop & Save",
        ["📋 Copia MD"] = "📋 Copy MD",
        ["🗑 Reset"] = "🗑 Reset"
    };

    private static readonly KeyValuePair<string, string>[] FallbackReplacements =
    {
        new("Temperatura", "Temperature"),
        new("Frequenza", "Frequency"),
        new("Tensione", "Voltage"),
        new("Voltaggio", "Voltage"),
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
        new("Guida", "Guide"),
        new("Latenza stim.:", "Est. latency:"),
        new("Usati:", "Used:"),
        new("Totale:", "Total:")
    };
}
