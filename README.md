# RyzenTuner v5.1.10 — by Hypekagest © 2026

> **Copyright © 2026 Hypekagest — Tutti i diritti riservati. È vietata la distribuzione, copia o modifica senza il consenso dell'autore.**

Applicazione desktop Windows (WPF / .NET 10) sviluppata da zero (*clean-room*) da **Hypekagest** per telemetria live, diagnostica per-core, monitoraggio WHEA, benchmark e tuning PBO2 / Curve Optimizer / Hybrid OC su processori **AMD Ryzen** — **Zero-WinRing0**, 100% compatibile con Windows Defender, Core Isolation (HVCI) e sistemi anti-cheat.

> Clean-room Windows desktop tuning & diagnostic utility for **AMD Ryzen 3000 / 5000 / 7000 / 9000** processors without vulnerable kernel drivers (`WinRing0`).

---

## CPU supportate & Limiti hardware di sicurezza (`RyzenSafetyEnvelope`)

Ogni operazione su tensioni, frequenze, limiti PBO2 e Curve Optimizer viene filtrata a monte da limiti rigidi specifici per architettura, per evitare valori pericolosi per il processore:

| Generazione | Codename / Socket | Curve Optimizer | Curve Shaper | Vcore Daily Consigliato | Tetto Rigido Vcore | Abort Termico |
|:---|:---|:---:|:---:|:---:|:---:|:---:|
| **Ryzen 3000** | Matisse (Zen 2 • AM4) | — | — | ≤ 1.225 V | 1.300 V | 88 °C |
| **Ryzen 5000** | Vermeer (Zen 3 • AM4) | `-30 .. +30` | — | ≤ 1.250 V | 1.325 V | 88 °C |
| **Ryzen 7000** | Raphael (Zen 4 • AM5) | `-35 .. +30` | — | ≤ 1.220 V | 1.280 V | 92 °C |
| **Ryzen 9000** | Granite Ridge (Zen 5 • AM5) | `-40 .. +30` | Min/Med/High/Max | ≤ 1.200 V | 1.260 V | 92 °C |

---

## Funzionalità principali

- **Interfaccia dark integrata (v4.0.1)**:
  - Finestra scura continua senza barra titolo bianca classica (`WindowChrome` + DWM dark frame), tipografia pulita `Segoe UI Variable Text` con pesi calibrati e contrasto riposante.
  - Barra laterale con viste (*Control Center*, *Auto-Tuner CO*, *Hybrid & Manual OC*, *Benchmark & Grafici*, *BIOS & Profili*, *PawnIO, Power & WHEA*, *RyzenPilot AI & Cloud*, *Hypekagest*).
  - **6 indicatori radiali live** sempre visibili: Clock Picco, Carico CPU, Temp Tctl, Vcore/VID, PPT Power, Eventi WHEA (14 gg).
  - **Card per singolo core** con barra di carico live, badge qualità e stepper rapidi `-` / `+` per Curve Optimizer.
- **Frequenze CPU dinamiche live (Zero-WinRing0)**:
  - Lettura reale del boost per singolo thread tramite `pdh.dll` (`% Processor Performance`) e fallback diretto kernel `NtQuerySystemInformation(100)` (APERF/MPERF), più topologia CCD e cache L2/L3 via `GetLogicalProcessorInformationEx`.
- **Auto-Tuner Curve Optimizer Adattivo (Coarse-to-Fine)**:
  - Ricerca progressiva a passi `-5` / `-10` con backoff automatico su errori WHEA/calcolo e margine di sicurezza 24/7 (`+2`).
  - Modalità predefinita **`GamingSim`** (simula il carico reale dei videogiochi moderni con SIMD, branch integer, accessi L2/L3 e micro-pause *frame-pacing*), oltre a `TransientBurst`, `MixedFloatInt`, `CacheStress`, `Avx2Heavy` e supporto a tool esterni (**`y-cruncher.exe`** / **`prime95.exe`**) con affinità hardware per singolo core.
  - **Console Eventi Live** ampia in primo piano con divisore ridimensionabile.
- **Hybrid OC Dinamico (1-Click ON/OFF) & All-Core OC Auto-Tuner**:
  - Interruttore immediato **ON / OFF**: passa automaticamente tra **P1** (Gaming: PBO2 + Curve Optimizer) e **P2** (Carichi pesanti: All-Core efficiente) con **Watchdog Termico e WHEA**.
  - **Auto-Tuner All-Core OC** integrato con 3 profili (*Sicuro*, *Bilanciato*, *Performance*).
- **Benchmark Single-Core / Multi-Core & Grafici Live (60s)**:
  - Carico ripetibile AVX2/FMA + Integer con storico salvato, MP Ratio e Delta % rispetto alla baseline.
- **Profili portatili (`.json`), Scheda BIOS & Report `.md`**:
  - Salvataggio, **Esporta / Importa Profilo `.json`** con validazione automatica dei limiti di sicurezza, export guida BIOS/UEFI `.txt` (incluso **Curve Shaper** su Ryzen 9000) ed export report diagnostico completo `.md`.
- **Bridge SMU Live opzionale via PawnIO + `ZenStates-Core.dll`**:
  - Installazione guidata 1-click dalla scheda *PawnIO, Power & WHEA* per abilitare sensori hardware live (Tctl/Vcore/PPT) e applicazione diretta in tempo reale su Windows senza `WinRing0`.
- **Gestione Piani Energetici Windows & WHEA Inspector**:
  - Switch rapido dei Piani Energetici Windows via `powrprof.dll` e scansione nativa Registro Eventi `Microsoft-Windows-WHEA-Logger` (`wevtapi.dll`) con mappatura `APIC ID → Core fisico`.

- **Pro Telemetry & Vdroop SVI2 (v4.6.x)** + **Enthusiast Lab PRO (v5.0.0 con Disclaimer di Sicurezza)**:
  - **Telemetria Vdroop reale SVI2 (`VID − Vcore` mV)**, impedenza VRM (`mΩ`), valutazione LLC, Clock Stretching `%`, Bottleneck Limiter, VSoC & Infinity Fabric `FCLK/UCLK/MCLK`, e grafico live 60s.
  - **Sezione dedicata Enthusiast Lab** protetta da disclaimer esplicito di responsabilità: Lettura Live BIOS/SMU, ranking **CPPC Preferred Cores + CCD0/CCD1 Hotspot**, **Zen 5 Curve Shaper 15-punti live**, **Overclock Asimmetrico per-CCD / per-Core**, **DCFR Idle/C-State Transient Tester**, **IPC Clock-Stretching Guard**, **App-Aware Auto Profile Switcher + X3D Smart Parking**, **RAM Timings & IMC Analyzer (stile ZenTimings)**, **Curva V/F Interattiva**, **Auto-Calibrazione VRM/LLC 10s**, **Gaming Micro-HUD Click-Through**, **Silicon Lottery Certificate (.png con SHA-256)** e **iGPU Curve Optimizer & Boost Tuner**.

---

## Compilazione da sorgente

Requisiti: Windows 10/11 x64 e **.NET 10 SDK** (`net10.0-windows`).

```powershell
dotnet build RyzenTuner.csproj -c Release -o publish
```

Avvia `publish\RyzenTuner.exe` (richiede elevazione UAC per l'accesso opzionale al driver firmato **PawnIO**).

---

## Copyright e Diritti d'Autore

**Copyright © 2026 Hypekagest. Tutti i diritti riservati.**

È vietata la distribuzione, riproduzione, modifica o condivisione non autorizzata di questo software senza il consenso scritto di **Hypekagest**. Consulta [LICENSE](LICENSE) per i dettagli completi.
