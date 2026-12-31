# RyzenTuner Pure Hardware Edition (`v5.2.2.1`) — Engineering Handoff & External Audit Report

> **Destinatari:** Senior Software/Hardware Engineers & External AI Review Agents (Claude, ChatGPT Astra, Fable, ecc.)
> **Versione pubblicata:** `v5.2.2.1` (Git commit `2e7c592` su `main`, tag `v5.2.2.1`)
> **Repository:** `https://github.com/Hypekagest/RyzenTuner` (Release: `https://github.com/Hypekagest/RyzenTuner/releases/tag/v5.2.2.1`)
> **Data generazione report:** 2026-12-31
> **Stack:** C# / WPF / `.NET 10` (`net10.0-windows`, x64) + `.NET Framework 4.8` x64 out-of-process privileged worker (`SmuHost.csproj`) + Zero-WinRing0 (`PawnIO` + `ZenStates-Core.dll`) + Native `ADLX`/`ADL2` (AMD) & `NVML`/`NVAPI` (NVIDIA) + Cloudflare Worker (`cloud/cloudflare-worker.js`).

---

## 1. Executive Summary & Mappa dell'Ecosistema

**RyzenTuner Pure Hardware Edition** è una suite desktop Windows *clean-room* dedicata esclusivamente al **tuning hardware puro di CPU AMD Ryzen (3000/5000/7000/9000 + X3D), DRAM DDR4/DDR5 e GPU AMD Radeon (RX 6000–9000) / NVIDIA GeForce (GTX 1000–RTX 5000)** senza driver vulnerabili `WinRing0`.

### Separazione Netta dell'Ecosistema (`f:\src\`)

| Progetto | Percorso | Ruolo Esclusivo | Sovrapposizione |
| :--- | :--- | :--- | :--- |
| **RyzenTuner Pure `v5.2.2.1`** | `f:\src\RyzenTuner-Pure` (+ `f:\src\RyzenTuner-Pure.Tests`) | Tuning silicio puro: CPU PBO2/CO/Curve Shaper/Hybrid/Manual OC, DRAM OC Lab + Micro-Bench, GPU Lab AMD/NVIDIA + VRAM Anti-ECC, Enthusiast Lab, RyzenPilot AI, WHEA & X3D Pro Optimizer. | **Zero** (espone solo `Ctrl+Alt+S` emergenza Stock e pubblica telemetria read-only in `live_status.json`). |
| **HypeBoost `v4.0`** | `f:\src\HypeBoost` (+ `f:\src\HypeBoost.Tests`) | Ottimizzazione gaming OS/runtime: Windows tweaks, ProBalance, Shader Cache Doctor, Game Discovery/CFG/FSO/Defender/Affinity/Upscaler swap, ETW FPS/1% Low/0.1% Low, Micro-HUD (`Ctrl+Alt+H`), Stuttermeter ETW + Top DPC Watch, In-Game A/B Benchmark. | **Zero** (può leggere `live_status.json` di RyzenTuner senza toccare SMU/ADLX). |
| **Archivio Legacy `v5.1.46`** | `f:\src\RyzenTuner` | Vecchia codebase monolitica + 19 installer storici locali conservati come archivio intatto. | Solo archivio locale (non più target di sviluppo). |

---

## 2. Cronistoria Completa di Tutto Ciò che è Stato Fatto (`v5.1.x` → `v5.2.2.1`)

### Fase 1 — Hardening di Sicurezza & Audit Critici (Post-Revisione Claude & ChatGPT Astra 6.3, `v5.1.45` → `v5.1.46`)
Tutti i bug P0/P1/P2 segnalati dalle revisioni esterne sono stati affrontati e coperti da test automatici:
- **SmuHost (`SmuHost\Program.cs`) Fail-Closed & Autonomo**:
  - Eliminati tutti i percorsi grezzi `raw VID` non validati: `SmuHost` accetta solo millivolt, valida autonomamente contro i limiti dell'architettura e converte internamente in VID.
  - Default fail-closed all'avvio (`_manualOcLocked = true`, `_maxSafeMv = 1150u`) finché non è verificata una CPU nota non-X3D.
  - Confinamento sicurezza DLL: `ZenStates-Core.dll` caricata solo se residente dentro la directory di RyzenTuner con verifica SHA-256 pinned (blocca DLL di sistema/sostituzioni TOCTOU).
  - Validazione autonoma su `HandlePbo()`, `HandleCo()`, `HandleCurveShaperSet()`.
  - `ReadOcModeFlag()` trasformato in 3 stati (`ManualOcActive`, `ManualOcDisabled`, `Unknown`): `HandleReset()` non dichiara mai "ripristino riuscito" senza lettura hardware positiva.
- **Coordinazione Hardware & Fenced Epochs (`Services\HardwareOperationCoordinator.cs`)**:
  - Lock esclusivo tra tuner, Hybrid OC, Emergency Reset (`Ctrl+Alt+S`) e Shutdown; `EmergencyReset` non sovrascrive mai `ShuttingDown` e sospende gli automatismi fino a conferma esplicita utente.
  - `OperationEpoch` monotono passato alle scritture SMU per scartare comandi obsoleti in volo dopo timeout/cancellazione.
- **Eliminazione False Certificazioni negli Auto-Tuner**:
  - Distinzione rigida tra `SimulatedOnly` e applicazione live verificata (`HardwareApplyStatus`: `Verified`, `AppliedUnverified`, `Partial`, `Simulated`, `Unsupported`, `Failed`, `Cancelled`, `Unknown`).
  - Nessun profilo certificato se AVX2 fallisce o se mancano campioni telemetrici (stato `Inconclusive`, mai sostituito dal target richiesto).
  - Blocco `try/finally` completo su `RunLightThreadSingleCoreOcAsync()`, gestione eccezioni worker non-cancellazione (`ExtractNonCancellationWorkerError`), e verifica di *re-test* dopo backoff CO.
  - Checkpoint crash recovery validato e instradato per `TunerKind` (`SingleCoreTableOc` non entra mai in `AllCoreOc`).
- **GPU AMD (RDNA 2 / 3 / 4) & NVIDIA (GTX 1000 → RTX 5000)**:
  - Fix bug critico **RDNA 4 (RX 9000)**: separazione strutturale tra clock assoluti (RDNA 2/3) e offset MHz/mV (RDNA 4) così `0 MHz` non viene più clampato erroneamente a `+300 MHz`.
  - Verifica **ADLX per-parametro** (readback effettivo confrontato parametro per parametro invece di `applied.Count > 0`) e rimozione fallback predefiniti finti (`500/2400/1100`) spacciati per dati reali.
  - Identificazione univoca GPU (UniqueId / PCI Device ID) e diagnostica termica onesta (niente falsi "Pasta termica degradata" con liquid metal su RDNA).
- **Softcoding & Cataloghi JSON (`Config\*.json`, `Services\ConfigCatalogService.cs`)**:
  - Spostati parametri envelope CPU, policy Auto-Tuner, preset DRAM e soglie advisor in `Config\hardware_catalog.json`, `Config\dram_presets_catalog.json`, `Config\advisor_telemetry_catalog.json`, **sempre clampati a compile-time contro tetti hardware immutabili** (un JSON manomesso non può mai sbloccare X3D o alzare Vcore oltre soglia sicura).
- **Auto-Updater Crittografico (`Services\AutoUpdateService.cs`)**:
  - Firma offline **ECDSA P-256** (`checksums.txt.sig`) verificata **prima** di scaricare lo ZIP.
  - Protezione **anti-downgrade / anti-retag** tramite intestazione firmata `version=X.Y.Z` vincolata al tag GitHub Release.
  - Staging atomico con backup e rollback transazionale.

### Fase 2 — Creazione `RyzenTuner-Pure` (`v5.2.0` → `v5.2.1`)
- **Rimozione totale dei moduli migrati in `HypeBoost v4.0`** (16 file eliminati: `GamingOverlayWindow.*`, `FrametimeMonitorService`, `StutterFlightRecorderService`, `FpsBottleneckAdvisorService`, `GameBoostEngineService`, `GameDiscoveryService`, `InGameAbBenchmarkService`, `AppAwareProfileService`, `X3dAffinityOptimizerService`, relativi modelli/VM e `game_rules_catalog.json`).
- **Spostamento VRAM Spillover & Performance-First Anti-ECC Tuner** dentro **GPU Lab (View 11)**.
- **Liberato `Ctrl+Alt+H`** per HypeBoost; mantenuto `Ctrl+Alt+S` come Emergenza Stock globale.
- **Snellimento UI & Rimozione Dead Code**:
  - Rimossa vista ridondante *Benchmark & Grafici* (`LiveChartControl.cs`, `BenchmarkHistory`, `GuideImg*`).
  - Accorpato **RyzenPilot AI & Cloud** dentro **Sistema, AI & WHEA** con **3 Sub-Tab scure** (`Driver SMU, Avvio & Power` | `RyzenPilot AI & Cloud Fleet` | `Registro WHEA & Diagnostica`).
  - Accorpata vista *Info & Copyright* dentro **Impostazioni & Info**; sidebar raggruppata per domini (`CPU & SILICIO` / `RAM & GPU` / `SISTEMA`).
- **Pro Silicon Suite (`v5.2.1`)**:
  - **Progetto dedicato `SmuHost\SmuHost.csproj`** (MSBuild .NET 4.8 x64 riproducibile) + esportazione separata simboli **`.pdb`** in `symbols\Release\` (rimossi dal pacchetto utente).
  - **Pre-Apply Hardware Diff Preview** (`Services\HardwareDiffBuilder.cs`) nel Control Center e Radeon GPU Lab.
  - **Dead-Man Switch 15 secondi** (`Views\StabilityConfirmDialog.xaml/.cs`) con rollback automatico su Manual CPU OC o GPU OC/UV aggressivi.
  - **S3 Sleep / Hibernate Resume SMU Guard** (`Services\PowerResumeGuardService.cs`) per rilevare e ripristinare CO/PBO2 dopo risveglio Windows (mai auto-apply cieco su Manual OC).
  - **Tray Low-Power Mode** (`1000 ms` → `4500 ms` quando minimizzato senza Hybrid OC) + isolamento polling CPU/SMU vs GPU su task paralleli.
  - **CCD0 / CCD1 Silicon Heatmap** live nel Control Center.
  - **Micro-Benchmark DRAM nativo (`ns` & `GB/s`)** (`Services\DramMicroBenchmarkService.cs`): Sattolo random single-cycle pointer-chase (anti-prefetcher) + banda SIMD Read/Write/Copy + `Δ vs Baseline`.
  - **Verifica Idle / C-State CO ("Anti-Reboot a Riposo")** (`Services\IdleCStateVerifierService.cs`).
  - **Bridge Cooperativo Read-Only per HypeBoost v4.0** (`Services\HypeBoostBridgeService.cs`, scrittura atomica `%LocalAppData%\RyzenTuner\live_status.json`).
  - **Export / Import Profili Condivisibili `.rtprofile`** (`Services\ShareableProfileService.cs`, integrità SHA-256 + clamp automatico sulla CPU destinataria).
  - **Supporto versioni a 3 e 4 cifre** (`5.2.1` per modifiche maggiori, `5.2.2.1` per hotfix minori) in `AutoUpdateService.cs` e `build_installer.ps1`.

### Fase 3 — Rifacimento CO Auto-Tuner, GamingSim v2, `y-cruncher` & Ryzen X3D Pro (`v5.2.2` → `v5.2.2.1`)
- **Fix definitivo del bug "CO sempre a `-30`"** (`Services\CurveOptimizerAdvisor.cs`, `MainViewModel.cs`):
  - Risolto bug off-by-one sull'ultimo pass: `RecommendedFinalOffset` non punta **mai** al prossimo step non testato (`NextTestOffset`); `ResolveFinalVerifiedSafeOffset()` blocca ogni core sul valore realmente verificato.
  - Margine extra automatico **`+2`** sui **CPPC Gold Core (#1 / #2)**; skip automatico dei core già stabilizzati nei cicli successivi.
- **GamingSim v2 + Motore Multi-Regime 3-Fasi** (`Services\PerCoreStressEngine.cs`):
  - Sostituito il vecchio loop leggero con **8 accumulatori FMA3/AVX2 paralleli** (saturazione di entrambe le porte FMA 256-bit) + `SQRT`/`Divide` + **FFT complessa Radix-2 1024-pt forward/inverse** (errore `< 1e-9`) + **16 MB L2/L3 Cache & Branch thrashing** + micro-transitori rapidi.
  - Esecuzione automatica **3-Fasi per core**: `1T Peak-Boost Sniper` (SMT OFF, 35%) → `Heavy FMA3 + 16 MB Cache` (45%, misura throughput reale in-stress) → `Idle C0↔C6 Transients` (20%).
  - **Anti-Clock Stretching in-stress**: se il throughput cala di `≥ 3.5%` rispetto al picco del core, convergenza e backoff immediati anche con `0` WHEA.
- **Integrazione Guidata 1-Click `y-cruncher`** (`Services\YCruncherIntegrationService.cs`):
  - Auto-rilevamento `y-cruncher.exe`, 5 preset pronti (`VT3`, `N63`, `BBP`, `KAG`, `Mix 24/7 BKT+VT3+N63`), download/apertura sito ufficiale e importazione ZIP con protezione anti Zip-Slip.
- **Pacchetto Ryzen X3D Pro Completo** (`Services\X3dProOptimizerService.cs`):
  - Sbloccato `+200 MHz` PBO Boost Override su **Zen 5 X3D (`9800X3D/9900X3D/9950X3D`)** tramite `SupportsPboBoostOverride` lasciando protetti 5000X3D/7000X3D.
  - Preset **X3D Thermal-Boost (`PPT/TDC/EDC`)** per Zen 3 / Zen 4 / Zen 5 X3D.
  - **VSoC & FCLK Efficiency Advisor live** (stima Watt PPT sprecati da VSoC alto in Auto BIOS + rilevamento `UCLK:MCLK 1:2`).
  - **Dual-CCD X3D (`7900X3D/7950X3D/9900X3D/9950X3D`)**: ruoli Heatmap `CCD 0 • 3D V-CACHE (96MB)` vs `CCD 1 • FREQUENCY`, CO asimmetrico per-CCD, **X3D Platform Health Check** (`amd3dvcacheSvc`, Piano Bilanciato Core Parking, Game Mode) e buffer `256 MB` nel DRAM Micro-Bench per bypassare `128 MB` L3.
  - Fix **`v5.2.2.1`**: pannello VSoC/FCLK completamente hardware-aware (su CPU non-X3D non mostra mai `"Capacità Silicio X3D: OK"` né `"Curve Shaper"`).
- **Fix UI Auto-Tuner CO**: wrapping automatico globale `AccessText`/`TextBlock` su tutte le CheckBox + `GridSplitter` verticale trascinabile per ridimensionare il pannello sinistro.

---

## 3. Inventario Codebase & Ordine di Lettura Consigliato per Auditor/Sviluppatori

**Dimensione attuale (`f:\src\RyzenTuner-Pure`):** `82` file sorgenti C#/XAML, `43,947` LOC.
**Suite di verifica (`f:\src\RyzenTuner-Pure.Tests\Program.cs`):** `100` gruppi di test, `279` `Assert(...)` — **`ALL TESTS PASSED.`**, `0` warning, `0` error.

### Ordine di revisione consigliato per rischio (dal più critico al più alto livello)

| Priorità | File | LOC | Cosa verificare criticamente |
| :---: | :--- | :---: | :--- |
| **P0** | `SmuHost\Program.cs` + `SmuHost\SmuHost.csproj` | 2,378 | Validazione autonoma tensioni/limiti, sicurezza IPC/DLL, lettura `GetOcMode()`, mapping core attivi su CCD asimmetrici (es. 7900X3D 6+6, 9600X 6C). |
| **P0** | `Services\RyzenSmuBridge.cs` | 1,631 | Gestione timeout pipe, epoch fencing, recovery pipe, coerenza readback sensori vs cache. |
| **P0** | `Services\HardwareOperationCoordinator.cs` | 586 | Race condition tra Emergency Reset, Shutdown, Hybrid OC e Tuner attivi. |
| **P0** | `Services\PerCoreStressEngine.cs` & `Services\CurveOptimizerAdvisor.cs` | 1,206 + 245 | Robustezza kernel GamingSim v2 (FMA3/FFT/16MB), 3-Regime timing, convergenza CO anti-`-30`, Clock Stretching threshold (`3.5%`). |
| **P0** | `Services\PerCoreOcAutoTuner.cs` & `Services\AllCoreOcAutoTuner.cs` | 1,726 + 626 | Integrità `finally` rollback, profili intermedi 5T-8T / 9T-16T, gestione `SimulatedOnly` e telemetria mancante. |
| **P0** | `Services\AdlxGpuController.cs` & `Services\RadeonGpuBridge.cs` | 922 + 1,107 | Gestione COM/SafeRelease, RDNA 4 offset vs RDNA 2/3 assoluti, selezione multi-GPU UniqueId, readback per-parametro. |
| **P1** | `Services\AutoUpdateService.cs` & `Services\SecurityHelper.cs` | 735 + ~300 | Firma ECDSA P-256, anti-downgrade 3/4 cifre, TOCTOU / ACL staging / rollback PowerShell handoff. |
| **P1** | `Services\HybridOcEngine.cs` & `Services\PowerResumeGuardService.cs` | 718 + 145 | Transizioni P1↔P2/Single-Core, isteresi, drift detection post-S3. |
| **P1** | `Services\DramMicroBenchmarkService.cs` & `Services\X3dProOptimizerService.cs` | 240 + 365 | Accuratezza latenza Sattolo pointer-chase (es. JIT/TLB/HugePages), stima potenza VSoC, controlli registro Dual-CCD X3D. |
| **P1** | `cloud\cloudflare-worker.js` & `Services\CloudFleetService.cs` | ~450 | Anti-poisoning, atomicità KV vs Durable Objects, sanitizzazione payload telemetrici. |
| **P2** | `ViewModels\MainViewModel*.cs` & `MainWindow.xaml` | ~8,468 + 2,948 | Architettura MVVM, memoria/binding churn, decomposizione del ViewModel principale. |

---

## 4. Limiti Noti, Debito Tecnico Onesto & Aree di Miglioramento per Altri Dev/AI

Questa sezione elenca **con totale trasparenza** ciò che resta migliorabile — è il punto di partenza ideale per una revisione tecnica seria:

1. **Decomposizione Architetturale (Debito Tecnico Principale)**
   - `ViewModels\MainViewModel.cs` (`3,679` LOC) e `MainWindow.xaml` (`2,948` LOC) sono ancora troppo grandi, nonostante la suddivisione in partial classes (`DramGpu`, `EasyMode`, `Enthusiast`, `NvidiaCompareLoc`, `PureSuite`, `Updates`, `Watchdog`).
   - **Miglioramento raccomandato**: estrarre `UserControl` + `ViewModel` indipendenti per ciascuna macro-vista (`ControlCenterView`, `AutoTunerView`, `DramLabView`, `GpuLabView`, `SystemView`, `SettingsView`) con DI container leggero (`Microsoft.Extensions.DependencyInjection`) e `ICommand` invece di click handler in `MainWindow.xaml.cs` (`1,847` LOC).

2. **Validazione Hardware Reale vs Test Simulati**
   - I `279` assert della suite automatica verificano logica, invarianti, sicurezza, protocolli e kernel CPU reali (FFT/FMA3/DRAM Bench/Idle C-State) ma girano in ambiente **Simulated/Safe SMU** su una sola macchina fisica (Ryzen 5 5600 + RX 6900 XT).
   - **Cosa serve testare su hardware reale**:
     - **Ryzen 9 7950X3D / 9950X3D (Dual-CCD X3D)**: verificare live `amd3dvcacheSvc`, mapping core CCD0/CCD1 in `SmuHost`, CO asimmetrico e buffer `256 MB` nel DRAM Micro-Bench.
     - **Ryzen 9000 (Zen 5) & Radeon RX 9070 / 9070 XT (RDNA 4)**: verificare live `+200 MHz` Fmax, Curve Shaper 15-punti e offset MHz/mV reali su ADLX driver recenti.
     - **Multi-GPU (es. iGPU Radeon AM5 + dGPU Radeon/NVIDIA)**: verificare matching `UniqueId` tra DXGI, ADLX e ADL2 in condizioni reali.

3. **Auto-Tuner CO & Hybrid OC: Miglioramenti di Seconda Generazione**
   - **Hybrid OC 5T–8T / 9T–16T**: i tier intermedi oggi vengono ancora interpolati come candidati dinamici PBO (`ProfileRowScope.DynamicPbo`); un passo successivo è testarli attivamente con carichi a 6T/12T e verificare le **transizioni rapide** `1T ↔ 8T ↔ All-Core` (dove avvengono i picchi di Vdroop).
   - **Pre-Crash Instability Detector**: oggi il campionamento passa ancora attraverso lo stesso canale IPC di `RyzenSmuBridge`; separarlo su un watchdog con timeout indipendente e timestamp per sensore migliorerebbe la reattività in caso di freeze parziale dello SMU.
   - **DRAM Micro-Benchmark (`ns`)**: il test Sattolo attuale usa memoria paginata standard 4 KB (quindi include il costo dei TLB miss su buffer 64–256 MB, risultando leggermente più alto di AIDA64 che usa *Large Pages* 2 MB quando `SeLockMemoryPrivilege` è disponibile). Supportare opzionalmente `VirtualAlloc(MEM_LARGE_PAGES)` quando il processo è elevato renderebbe i nanosecondi 1:1 con AIDA64!

4. **Cloud Fleet (`cloud\cloudflare-worker.js`)**
   - Cloudflare Workers KV è *eventually consistent* (non transazionale su read-modify-write concorrenti). Migrare l'aggregatore fleet a **Cloudflare Durable Objects** (o D1 SQLite con transazioni) eliminerebbe completamente le race condition sotto traffico elevato e permetterebbe filtraggio per `(CPU SKU, AGESA/BIOS, Motherboard, Tipo Carico)`.

5. **Sicurezza Supply-Chain & Packaging**
   - **Code Signing Authenticode (OV/EV o Azure Trusted Signing)** per `RyzenTuner.exe`, `RyzenTuner.SmuHost.exe` e `RyzenTuner-Setup.exe` per eliminare gli avvisi Windows SmartScreen sugli utenti finali (oggi l'auto-updater usa già ECDSA P-256 offline per l'integrità interna, ma l'installer iniziale non è ancora firmato Authenticode).
   - **Unificazione in `HypeSuite`** (`RyzenTuner Pure` + `HypeBoost v4.0` con installer modulare unico e consumo live di `live_status.json` nel Micro-HUD di HypeBoost).

---

## 5. Comandi di Build, Verifica & Release (Riproducibili)

### Compilazione e Test Locali
```powershell
# Compila RyzenTuner (.NET 10) + SmuHost.csproj (.NET 4.8 x64) + simboli .pdb
dotnet build f:\src\RyzenTuner-Pure\RyzenTuner.csproj -c Release

# Compila ed esegue l'intera suite automatica (100 gruppi, 279 assert, zero scritture hardware)
dotnet build f:\src\RyzenTuner-Pure.Tests\RyzenTuner.Tests.csproj -c Release
& f:\src\RyzenTuner-Pure.Tests\bin\Release\net10.0-windows\RyzenTuner.Tests.exe
```

### Stato Artefatti Pubblicati (`v5.2.2.1`)
- **GitHub Release:** `https://github.com/Hypekagest/RyzenTuner/releases/tag/v5.2.2.1`
- **`RyzenTuner-Setup-v5.2.2.1.exe`** — `2.43 MB` — `SHA-256: a43ed5453454ea252b3647e9a30201dfad16e003e9a6490798c4da622cb8b3df`
- **`RyzenTuner-v5.2.2.1-win-x64.zip`** — `2.34 MB` — `SHA-256: 365b29ebd0f8c96dba6a26b66aabf24ca3dfb62de0bc1b44fa88cb4e97a06610`
- **`checksums.txt` + `checksums.txt.sig`** — firma ECDSA P-256 verificata (`verified=True`), header anti-downgrade `version=5.2.2.1`.
- **Simboli di debug separati (non inclusi nello ZIP utente):** `f:\src\RyzenTuner-Pure\symbols\Release\RyzenTuner.pdb` e `RyzenTuner.SmuHost.pdb`.

---

## 6. Prompt Consigliato per Revisione Esterna (da incollare ad altri Agenti AI / Senior Dev)

> *"Analizza questo report insieme ai sorgenti prioritari (`SmuHost/Program.cs`, `Services/RyzenSmuBridge.cs`, `Services/PerCoreStressEngine.cs`, `Services/CurveOptimizerAdvisor.cs`, `Services/PerCoreOcAutoTuner.cs`, `Services/AdlxGpuController.cs`, `Services/X3dProOptimizerService.cs`, `Services/AutoUpdateService.cs`, `cloud/cloudflare-worker.js`). Classifica solo bug reali dimostrabili da codice o rischi hardware concreti in P0/P1/P2, proponendo patch minime verificabili e test riproducibili per ciascun rilievo."*
