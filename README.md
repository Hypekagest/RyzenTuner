# RyzenTuner v5.2.3 — Pure Hardware Edition & HypeSuite (by Hypekagest © 2026)

> **Copyright © 2026 Hypekagest — Tutti i diritti riservati. È vietata la distribuzione, copia o modifica senza il consenso scritto dell'autore.**

Applicazione desktop Windows (WPF / .NET 10) sviluppata da zero (*clean-room*) da **Hypekagest**, dedicata esclusivamente al **tuning hardware puro di CPU AMD Ryzen, DRAM e GPU AMD/NVIDIA** — **Zero-WinRing0**, 100% compatibile con Windows Defender, Core Isolation (HVCI) e sistemi anti-cheat.

> Clean-room Windows Pure-Silicon hardware tuning & stability suite for **AMD Ryzen 3000 / 5000 / 7000 / 9000**, **DDR4 / DDR5 DRAM**, **AMD Radeon RX 6000 / 7000 / 9000 (RDNA 2 / 3 / 4)** and **NVIDIA GeForce GTX 1000 → RTX 5000** — with zero vulnerable kernel drivers (`WinRing0`).

---

## Novità Principali — v5.2.3 (HypeSuite Unified Suite + Bridge Bidirezionale HypeBoost v4.1.1)

- **Bridge Bidirezionale Opt-In `RyzenTuner Pure ↔ HypeBoost v4.1.1`**:
  - **Telemetria live (Read-Only)**: pubblica atomicamente profilo/tier Hybrid OC, temperatura CPU, Vdroop, Clock Stretching e WHEA in `%LocalAppData%\RyzenTuner\live_status.json` per la nuova **Silicon Pill `RT`** nel Micro-HUD di HypeBoost (zero doppio polling SMU/ADLX).
  - **Server Named Pipe IPC (`HypeBoost_RyzenTuner_IPC_v1`, opt-in OFF di default)**: protetto con `PipeOptions.CurrentUserOnly`, riceve `PING`, `ENGAGE_GAMING` (salva snapshot Desktop CPU+GPU e applica profilo Gaming `ALL (GAME)` + GPU) e `DISENGAGE_GAMING` (ripristina esattamente i profili Desktop precedenti).
- **Lancio Rapido 1-Click tra le due App**: tasto **`🚀 Apri HypeBoost`** nella sidebar di RyzenTuner Pure e **`⚡ Apri RyzenTuner`** in HypeBoost con auto-rilevamento in `HypeSuite` o installazione standalone.
- **Installer Unificato Modulare `HypeSuite-Setup-v1.0.0.exe`**: installa **RyzenTuner Pure v5.2.3** e **HypeBoost v4.1.1** insieme in `C:\Program Files\HypeSuite\` con scelta modulare, auto-rilevamento CPU AMD/Intel, protezione Zip-Slip e uninstaller unico pulito.

## Novità Principali — v5.2.2 (CO Auto-Tuner Multi-Regime + GamingSim v2 + y-cruncher)

- **CO Auto-Tuner Multi-Regime 3-Fasi (CoreCycler-Pro)**:
  - **Fix definitivo anti-`-30`**: eliminato il bug off-by-one dell'ultimo ciclo — nessun core viene mai salvato su uno step CO non testato; margine extra automatico (`+2`) sui **CPPC Gold Core (#1/#2)** che raggiungono i bin boost 1T più alti.
  - **3 Regimi su ogni core**: `1T Peak-Boost Sniper` (SMT OFF, FFT + SQRT/Div al clock 1T massimo) → `Heavy FMA3 8-Accumulatori + Cache L2/L3 16 MB` → `Idle C0↔C6 Transients` (2–12 ms burst ↔ C6 sleep).
  - **Anti-Clock Stretching in tempo reale**: misura il throughput reale *durante* lo stress pesante e blocca/arretra automaticamente il CO se la resa cala di `≥ 3.5%` (anche con 0 errori WHEA).
- **GamingSim v2 ad alta sensibilità**:
  - Kernel parallelo **FMA3/AVX2 a 8 accumulatori** (satura entrambe le porte FMA 256-bit di Zen 3/4/5) + **FFT complessa 1024-pt forward/inverse roundtrip** (tolleranza `< 1e-9`) + **16 MB L2/L3 Cache & Branch thrashing** + micro-transitori rapidi.
- **Integrazione Guidata 1-Click `y-cruncher` (VT3 / N63 / BBP / KAG)**:
  - Auto-rilevamento, download/importazione ZIP protetta contro Zip-Slip e preset pronti (`VT3`, `N63`, `BBP`, `KAG`, `Mix 24/7`) con affinità per-core automatica senza configurare righe di comando.
- **Pacchetto Ryzen X3D Pro Completo (5000X3D / 7000X3D / 9000X3D)**:
  - **Sblocco `+200 MHz` PBO Boost Override su Zen 5 X3D** (`9800X3D / 9900X3D / 9950X3D`) mantenendo la protezione sui 5000X3D/7000X3D.
  - **Preset X3D Thermal-Boost (`PPT/TDC/EDC`)**: sweet-spot anti-throttle V-Cache (es. `100W/70A/100A` su 5800X3D, `85W/68A/100A` su 7800X3D, `+200 MHz` su 9800X3D).
  - **X3D `VSoC` & `FCLK` Efficiency Advisor live**: rileva tensione VSoC eccessiva in Auto BIOS stimando i Watt PPT recuperabili verso i core CPU + guida `UCLK=MCLK 1:1` e `FCLK 2133–2200 MHz`.
  - **Dual-CCD X3D (`7900X3D / 7950X3D / 9900X3D / 9950X3D`)**: etichette `CCD0 • 3D V-CACHE (96MB)` vs `CCD1 • FREQUENCY` nella Heatmap, CO asimmetrico per-CCD, **X3D Platform Health Check** (servizio `amd3dvcacheSvc`, Piano Bilanciato Core Parking, Game Mode) e buffer `256 MB` nel Micro-Benchmark DRAM per superare i `128 MB` di L3.
- **Fix leggibilità Auto-Tuner CO**: wrapping automatico su tutte le checkbox e divisore trascinabile (`GridSplitter`) per ridimensionare liberamente il pannello sinistro.

## Novità Principali — v5.2.1 Pure Hardware Edition

- **Architettura Pure-Silicon (Zero sovrapposizione con HypeBoost v4.0)**:
  - Tutto il tuning hardware puro (CPU PBO2/CO/Hybrid/Manual OC, DRAM OC Lab, GPU Lab AMD/NVIDIA, VRAM Anti-ECC, Enthusiast Lab, RyzenPilot AI & WHEA) vive in **RyzenTuner**.
  - **Bridge Cooperativo Read-Only (`%LocalAppData%\RyzenTuner\live_status.json`)**: pubblica atomicamente stato profilo attivo, Vdroop, Clock Stretching, temperature CPU/GPU e stato SMU così la suite gemella **HypeBoost v4.0** (FPS/Stuttermeter, Micro-HUD e OS Game-Boost) può leggerli **senza doppio polling SMU/ADLX** e con zero conflitti hotkey (`Ctrl+Alt+S` resta l'emergenza Stock globale).
- **UI Snellita, Raggruppata per Domini & Zero-Overhead**:
  - Sidebar pulita raggruppata in **`CPU & SILICIO`** / **`RAM & GPU`** / **`SISTEMA`** (rimosso il tab separato *Benchmark & Grafici*; **RyzenPilot AI & Cloud** integrato con sub-tab scure dentro **Sistema, AI & WHEA**; *Info & Copyright* integrato in **Impostazioni & Info**).
  - **Mappa Silicio CCD0/CCD1 Heatmap** in tempo reale nel Control Center (carico per core, CPPC Gold Core, CO attivo e stato WHEA).
  - **Tray Low-Power Mode**: quando ridotta nella System Tray con Hybrid OC spento, rallenta automaticamente il polling da `1000 ms` a `4500 ms` per **0% overhead in gioco**, con isolamento su task paralleli tra polling CPU/SMU e driver GPU.
- **Protezione Hardware Pro**:
  - **Dead-Man Switch 15 secondi ("Conferma Stabilità")**: conto alla rovescia automatico dopo Manual All-Core OC o GPU OC/Undervolt aggressivi con **rollback automatico immediato** allo snapshot precedente se non confermi.
  - **S3 Sleep / Hibernate Resume SMU Guard**: rileva i reset silenziosi dello SMU dopo la sospensione di Windows e riapplica in sicurezza PBO2/CO (senza mai forzare alla cieca un Manual OC).
  - **Pre-Apply Hardware Diff Preview**: barra delta live (`🔍 PRE-APPLY DIFF`) nel Control Center e nel GPU Lab prima di scrivere su SMU/ADLX.
  - **Progetto dedicato `SmuHost.csproj` + simboli `.pdb` separati**: build riproducibile x64 con `.pdb` conservati separatamente per l'analisi dei crash.
- **Nuovi Strumenti Pure-Silicon**:
  - **Micro-Benchmark DRAM nativo (`ns` & `GB/s`)** dentro **DRAM OC Lab**: pointer-chasing casuale Sattolo (buffer `≥ 2× L3` anti-prefetcher) + banda SIMD multi-thread Read/Write/Copy con confronto `Δ vs Baseline` (stile mini-AIDA64, zero dipendenze esterne).
  - **Verifica Rapida Idle / C-State CO ("Anti-Reboot a Riposo")**: test core-per-core dei transitori rapidi C0 ↔ C6 (1–5% carico) con checksum deterministico e rilevamento WHEA per individuare i core instabili a riposo.
  - **Profili Condivisibili Firmati (`.rtprofile`)**: export/import con integrità **SHA-256** e clamp automatico ai limiti `RyzenSafetyEnvelope` della CPU destinataria (inclusa protezione automatica X3D).

---

## CPU supportate & Limiti hardware di sicurezza (`RyzenSafetyEnvelope`)

Tutti i parametri inviati allo SMU vengono validati sia lato UI che autonomamente nel processo privilegiato `RyzenTuner.SmuHost.exe` (*fail-closed* su CPU non mappate o 3D V-Cache protette):

| Generazione | Codename / Socket | Curve Optimizer | Curve Shaper | Vcore Daily Consigliato | Tetto Rigido Vcore | Abort Termico |
|:---|:---|:---:|:---:|:---:|:---:|:---:|
| **Ryzen 3000** | Matisse (Zen 2 • AM4) | — | — | ≤ 1.225 V | 1.300 V | 86 °C |
| **Ryzen 5000** | Vermeer (Zen 3 • AM4) | `-30 .. +30` | — | ≤ 1.275 V | 1.350 V | 88 °C |
| **Ryzen 5000X3D** | Vermeer X3D (AM4) | `-30 .. 0` | — | Manual OC Bloccato | 1.150 V | 89 °C |
| **Ryzen 7000** | Raphael (Zen 4 • AM5) | `-35 .. +30` | — | ≤ 1.220 V | 1.300 V | 92 °C |
| **Ryzen 7000X3D** | Raphael X3D (AM5) | `-35 .. +30` | — | Manual OC Bloccato | 1.120 V | 89 °C |
| **Ryzen 9000** | Granite Ridge (Zen 5 • AM5) | `-40 .. +30` | 15 punti Live | ≤ 1.200 V | 1.280 V | 95 °C |
| **Ryzen 9000X3D** | Granite Ridge X3D (AM5) | `-40 .. +30` | 15 punti Live | ≤ 1.140 V | 1.195 V | 92 °C |

---

## Funzionalità Complete della Suite

- **Control Center & EZ Mode / Advanced Mode**:
  - Modalità **EZ Mode** 1-click (*Silenzioso*, *Gaming Bilanciato*, *Prestazioni Max*, Auto-Calibrazione, Before/After Compare) e cockpit completo **Advanced Mode**.
  - **6 indicatori radiali live** + barra Pro Telemetry (**Vdroop reale SVI2**, impedenza VRM `mΩ`, Clock Stretching `%`, Bottleneck Limiter, VSoC/FCLK, MHz/W) + **Profiles Table** (`1T-4T`, `5T-8T`, `9T-16T`, `ALL GAME`, `ALL AVX2`, `AUTO-TUNER`, `CUSTOM`, `MANUAL OC`).
- **Auto-Tuner Curve Optimizer & Hybrid OC Dinamico**:
  - Ricerca adattiva per-core con baseline IPC CO=0, verifica anti-Clock-Stretching, modalità **CoreCycler 24/7**, supporto `y-cruncher` / `Prime95`, sequenza completa Single-Core 1T + All-Core + AVX2 e **Verifica Idle/C-State**.
  - **Hybrid OC Dinamico Multi-Tier** con watchdog termico e WHEA + ripristino emergenza globale `Ctrl+Alt+S`.
- **DRAM OC Lab (DDR4 / DDR5)**:
  - Identificazione SPD chip/die RAM, calcolatore live-anchored POST-safe con mappatura **1:1 AMD Ryzen Master** + finestra floating affiancabile, ML locale, test stabilità e **Micro-Benchmark Latenza (`ns`) & Banda (`GB/s`)**.
- **GPU Lab (AMD Radeon RX 6000–9000 & NVIDIA GeForce GTX 1000–RTX 5000)**:
  - Controllo live nativo **ADLX / ADL** (RDNA 2/3/4 inclusi offset nativi RX 9000) e **NVML / NVAPI** (NVIDIA), curva ventole interattiva a 5 punti, readback per-parametro verificato, profili salvati, **VRAM Spillover Monitor & Performance-First Auto-Tuner**, export XML Adrenalin e **Game Crash Guard (TDR 4101 + WHEA)**.
- **Enthusiast Lab (PRO)**:
  - Sync live BIOS/SMU, **Zen 5 Curve Shaper 15-punti live**, OC asimmetrico per-CCD/per-Core, **Auto-Calibrazione VRM/LLC 10s**, Curva V/F interattiva, Analizzatore RAM/IMC, **Silicon Lottery Certificate (`.png` con SHA-256)** e tuning iGPU.
- **Aggiornamenti Automatici Sicuri (ECDSA P-256)**:
  - Auto-updater integrato tramite GitHub Releases con verifica firma crittografica offline `checksums.txt.sig` (ECDSA P-256), protezione anti-downgrade/anti-retag `version=X.Y.Z`, staging atomico con rollback automatico e supporto a versioni minori a 4 cifre (`5.2.1.1`) e maggiori (`5.2.2`).

---

## Politica di Versionamento

- **Modifiche maggiori / nuove funzionalità**: incremento del terzo numero (es. `5.2.0` → `5.2.1` → `5.2.2`).
- **Hotfix / modifiche minori**: incremento del quarto numero (es. `5.2.1` → `5.2.1.1`), senza mai sovrascrivere una release già pubblicata.

---

## Compilazione e Test da Sorgente

Requisiti: Windows 10/11 x64 e **.NET 10 SDK** (`net10.0-windows`).

```powershell
# Compila RyzenTuner + SmuHost.csproj (con simboli .pdb)
dotnet build RyzenTuner.csproj -c Release

# Esegue la suite completa di verifica automatica (modalità simulata, zero scritture hardware)
dotnet run --project ..\RyzenTuner-Pure.Tests\RyzenTuner.Tests.csproj -c Release
```

Avvia `RyzenTuner.exe` (richiede elevazione UAC per l'accesso opzionale al driver firmato **PawnIO**).

---

## Copyright e Diritti d'Autore

**Copyright © 2026 Hypekagest. Tutti i diritti riservati.**

È vietata la distribuzione, riproduzione, modifica o condivisione non autorizzata di questo software senza il consenso scritto di **Hypekagest**. Consulta [LICENSE](LICENSE) per i dettagli completi.
