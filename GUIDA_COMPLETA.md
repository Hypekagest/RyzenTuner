# 📖 RyzenTuner v5.1.1 — Guida Completa Illustrata

> **Autore:** Hypekagest © 2026 — Tutti i diritti riservati. Vietata la distribuzione senza consenso.  
> **Compatibilità:** AMD Ryzen 3000 (Zen 2), 5000 (Zen 3), 7000 (Zen 4), 8000G, 9000 (Zen 5) e serie X3D — **100% Zero-WinRing0** (driver Microsoft-firmato **PawnIO**).

Questa guida spiega **a cosa serve ogni singola sezione, indicatore e pulsante** di RyzenTuner, con gli **screenshot reali** di tutte le schermate e l'ordine consigliato per ottenere il massimo FPS e la massima stabilità in completa sicurezza.

---

## Indice rapido
1. [Barra Superiore & Pro Telemetry (sempre visibile)](#1-barra-superiore--pro-telemetry-sempre-visibile)
2. [Control Center — Modalità, Core Cards & Profiles Table](#2-control-center--modalità-core-cards--profiles-table)
3. [Auto-Tuner CO — Undervolt Adattivo Per-Core](#3-auto-tuner-co--undervolt-adattivo-per-core)
4. [Hybrid & Manual OC — Hybrid OC, All-Core OC e Gaming OC Auto](#4-hybrid--manual-oc--hybrid-oc-all-core-oc-e-gaming-oc-auto)
5. [Benchmark & Grafici — Prestazioni SC/MC e Telemetria 60s](#5-benchmark--grafici--prestazioni-scmc-e-telemetria-60s)
6. [BIOS & Profili — Limiti PBO2, Export JSON e Guida BIOS/UEFI](#6-bios--profili--limiti-pbo2-export-json-e-guida-biosuefi)
7. [PawnIO, Power & WHEA — Driver Sicuro, Avvio Automatico e Diagnostica](#7-pawnio-power--whea--driver-sicuro-avvio-automatico-e-diagnostica)
8. [RyzenPilot AI & Cloud Fleet — Machine Learning Adattivo](#8-ryzenpilot-ai--cloud-fleet--machine-learning-adattivo)
9. [Enthusiast Lab (PRO) — Area Sperimentale con Adattamento Automatico CPU](#9-enthusiast-lab-pro--area-sperimentale-con-adattamento-automatico-cpu)
10. [Guida Integrata & Percorso Consigliato Passo-Passo](#10-guida-integrata--percorso-consigliato-passo-passo)

---

## 1. Barra Superiore & Pro Telemetry (sempre visibile)

In alto, in ogni schermata, hai sempre sotto controllo i parametri vitali del processore e dei VRM:

| Indicatore | A cosa serve | Valori ottimali |
|:---|:---|:---|
| **CLOCK PICCO** | Frequenza dinamica reale più alta tra i core attivi. | Sale verso il Max Boost in gaming. |
| **CARICO CPU** | Percentuale di carico media su tutti i thread logici. | 1–10% in idle, 40–95% in gioco/render. |
| **TEMP TCTL** | Temperatura reale di giunzione letta dallo SMU via PawnIO. | < 75 °C in gaming, < 88 °C sotto stress. |
| **VCORE / VID** | Tensione reale SVI2 applicata ai core. | ~1.05–1.28 V sotto carico. |
| **PPT POWER** | Assorbimento reale del package CPU rispetto al limite PPT attivo. | Dipende dalla CPU (65–200 W). |
| **WHEA (14 GG)** | Errori hardware CPU/Cache registrati da Windows negli ultimi 14 giorni. | **0** (qualsiasi WHEA indica instabilità). |
| **VDROOP LIVE & VRM LLC** | Caduta di tensione reale sotto carico (`VID richiesto − Vcore SVI2` in `mV`) + impedenza della linea VRM (`mΩ`). | **15–40 mV** = LLC Ottimale. Oltre 65 mV conviene alzare LLC nel BIOS. |
| **CLOCK STRETCHING** | Differenza % tra clock richiesto e clock effettivo sotto carico. | **0–3%** (oltre 5–8% stai perdendo FPS reali). |
| **BOTTLENECK LIMITER** | Mostra cosa sta limitando il boost in quell'istante (`PPT`, `TDC`, `EDC`, `TERMICO`, `VDROOP` o `LIBERO`). | `LIBERO` in gaming. |
| **VSOC & INFINITY FABRIC** | Tensione del controller di memoria (VSoC) e sincronizzazione `FCLK:UCLK:MCLK`. | **1:1 SYNC** su DDR4 (AM4) e `UCLK=MCLK 1:1` su DDR5 (AM5). |
| **MARGINE TERMICO** | Quanti gradi mancano al limite di sicurezza prima del taglio di frequenza. | > +10 °C in gioco. |
| **EFFICIENZA & VCORE** | Rapporto `MHz / W` e intervallo Vcore Min/Max della sessione. Tasto `↺` per azzerare i picchi. | Più alto è `MHz/W`, migliore è l'undervolt. |

---

## 2. Control Center — Modalità, Core Cards & Profiles Table

![Control Center](docs/screenshots/01_control_center.png)

**A cosa serve:** è la plancia principale per controllare lo stato di ogni singolo core e attivare i profili in 1 click.

- **4 Schede Modalità Operative (in alto):**
  - **ECO / STOCK:** massima efficienza, temperature minime, limiti conservativi.
  - **PBO2 + CURVE OPTIMIZER:** consigliata per uso quotidiano e gaming (boost dinamico + undervolt per-core).
  - **HYBRID OC (P1 ↔ P2):** usa PBO2 in gaming e passa automaticamente all'All-Core OC nei carichi pesanti.
  - **MANUAL ALL-CORE OC:** frequenza e Vcore fissi entro i limiti sicuri (bloccata automaticamente sugli X3D protetti come 5800X3D/7800X3D).
- **Card per Singolo Core:** mostrano frequenza live, carico %, badge qualità, **ranking CPPC (`★ Gold` / `☆ Silver`)**, **VID per-core**, conteggio WHEA e pulsanti `-` / `+` per regolare subito il Curve Optimizer di quel core. Nell'intestazione è visibile anche l'**Hotspot CCD0 / CCD1**.
- **Profiles Table (in basso a sinistra, stile Hydra):** contiene i profili pronti per ogni tipo di carico (`1T-4T`, `5T-8T`, `9T-16T`, `ALL (GAME)`, `ALL (AVX2)`, `CUSTOM #1/#2`, `MANUAL OC`). Clicca `⚡` per attivare subito un profilo sullo SMU.
- **Auxiliary CO Table (in basso a destra):** riepilogo compatto per ogni core di **CO LT** (carichi leggeri), **CO MT** (carichi multi-thread) e **Max MHz** misurato.
- **Tasti in alto a destra:** **Applica Live (SMU)** scrive subito il profilo attivo nella CPU senza riavviare; **Ripristina Stock** riporta istantaneamente tutto ai valori sicuri di fabbrica (`CO = 0`).

---

## 3. Auto-Tuner CO — Undervolt Adattivo Per-Core

![Auto-Tuner CO](docs/screenshots/02_autotuner_co.png)

**A cosa serve:** trova automaticamente il miglior **Curve Optimizer (undervolt)** stabile per ogni singolo core del tuo Ryzen, migliorando boost e abbassando le temperature di 5–12 °C.

- **Profili di velocità:**
  - *Rapido* (`15s/core`, 2 cicli): test veloce esplorativo.
  - *Bilanciato* (`30s/core`, 3 cicli): consigliato per uso quotidiano.
  - *Approfondito* (`60s/core`, 4 cicli): certificazione massima.
- **Modalità di carico (Workload):**
  - **`GamingSim` (predefinito):** simula videogiochi reali (SIMD, logica branch, L2/L3 e micro-pause frame-pacing).
  - **`DCFR Idle / C-State Transient`:** alterna micro-impulsi di 2–14 ms a sleep profondi per scovare i crash WHEA-18 a basso carico/idle.
  - **`TransientBurst`, `MixedFloatInt`, `CacheStress`, `Avx2Heavy`** e supporto a tool esterni (`y-cruncher` / `Prime95`).
- **Come funziona:** parte con passi rapidi (`-5`), verifica ogni core con affinità hardware bloccata, controlla in tempo reale errori WHEA, mismatch di calcolo e (se attivo) la **soglia IPC di Clock Stretching**. A fine test salva automaticamente un nuovo profilo dedicato (`Auto-Tuner Profile`, `Auto-Tuner Profile 2`, ...) nella cartella condivisa `%LocalAppData%\RyzenTuner\Profiles`.

---

## 4. Hybrid & Manual OC — Hybrid OC, All-Core OC e Gaming OC Auto

![Hybrid & Manual OC](docs/screenshots/03_hybrid_manual_oc.png)

**A cosa serve:** gestire l'overclock dinamico e automatico con protezione anti-crash.

- **Hybrid OC (ON / OFF 1-Click):** quando è su **ON**, mantiene PBO2 + CO in gaming (**P1**) per avere il massimo boost single-core, e quando il carico supera la soglia (es. rendering/export video) passa automaticamente a **P2** (All-Core OC efficiente). Se la temperatura supera il limite o compare un errore WHEA, il Watchdog ripristina subito P1/Stock.
- **Auto-Tuner All-Core OC:** parte da una frequenza sicura e sale a step selezionabili di **25 MHz** o **50 MHz** finché non rileva instabilità (o intervento del **Pre-Crash Guard stile Phoenix**), poi torna indietro di **-25 MHz** ed esegue una **doppia verifica 2/2 consecutiva** prima di salvare.
- **Crea Profilo Gaming OC Auto:** preserva i tuoi CO già certificati dall'Auto-Tuner CO (non li resetta!), testa l'overclock effettivo fino al massimo stabile con doppia verifica 2/2 e aggiorna coerentemente `ALL (GAME)`, `1T-4T`, `5T-8T`, `9T-16T` e `ALL (AVX2)`.
- **Checkpoint Anti-Crash Automatico:** prima di ogni step, RyzenTuner salva su disco l'ultimo step stabile e quello in prova. Se il PC dovesse riavviarsi durante un test spinto, al riavvio l'app recupera automaticamente tutti i progressi e ti chiede se riprendere direttamente la verifica 2/2 da `-25 MHz` sotto il punto di crash.

---

## 5. Benchmark & Grafici — Prestazioni SC/MC e Telemetria 60s

![Benchmark & Grafici](docs/screenshots/04_benchmark_grafici.png)

**A cosa serve:** misurare concretamente se le tue modifiche aumentano davvero le prestazioni (e verificare che non ci sia Clock Stretching).

- **Benchmark Nativo Single-Core / Multi-Core:** calcola punteggio SC, MC, rapporto `MP Ratio` e **Delta %** rispetto alla sessione precedente, salvando tutto nello storico persistente.
- **3 Grafici Live (ultimi 60 secondi):**
  1. **Frequenza CPU (Media vs Picco MHz)**
  2. **Carico CPU (%)**
  3. **Vdroop SVI2 (mV) & Temperatura Tctl (°C)** — utilissimo per vedere l'andamento della tensione e dei VRM durante uno stress test o subito dopo una sessione di gioco.

---

## 6. BIOS & Profili — Limiti PBO2, Export JSON e Guida BIOS/UEFI

![BIOS & Profili](docs/screenshots/05_bios_profili.png)

**A cosa serve:** gestire i profili portatili e tradurre i risultati in impostazioni permanenti nel BIOS della scheda madre.

- **Gestione Profili:** crea, salva, elimina, **Esporta / Importa `.json`** (con controllo automatico dei limiti di sicurezza `RyzenSafetyEnvelope`). Tutti i salvataggi risiedono in `%LocalAppData%\RyzenTuner\Profiles` e sono **automaticamente condivisi tra tutte le versioni** di RyzenTuner.
- **Slider PBO2:** regola **PPT (W)**, **TDC (A)**, **EDC (A)**, **Max CPU Boost Override (±200 MHz)** e CO rapido su tutti i core. Sui Ryzen 9000 mostra automaticamente anche i controlli Curve Shaper.
- **Scheda BIOS / UEFI Pronta all'Uso:** genera in tempo reale il riepilogo esatto delle voci da inserire nel BIOS (AMD Overclocking → PBO → Curve Optimizer per-core), copiabile negli appunti o esportabile in `.txt`.

---

## 7. PawnIO, Power & WHEA — Driver Sicuro, Avvio Automatico e Diagnostica

![PawnIO, Power & WHEA](docs/screenshots/06_pawnio_power_whea.png)

**A cosa serve:** configurare l'accesso hardware sicuro senza WinRing0 e diagnosticare eventuali errori hardware.

- **PawnIO & ZenStates-Core:** verifica lo stato del driver firmato Microsoft **PawnIO** e di `ZenStates-Core.dll`, con pulsanti 1-click per installare/ricaricare lo SMU Live.
- **Avvio Automatico Windows (con Guard Anti-Bootloop):** applica automaticamente il tuo ultimo profilo stabile all'accesso di Windows (opzionalmente minimizzato). Se Windows dovesse riavviarsi durante l'applicazione, al boot successivo l'app salta automaticamente l'auto-apply per impedire qualsiasi boot-loop.
- **Piani Energetici Windows:** cambia al volo tra Bilanciato, Prestazioni Elevate e Risparmio Energetico.
- **WHEA Hardware Event Inspector:** legge il registro di sistema `Microsoft-Windows-WHEA-Logger` e mappa ogni errore `APIC ID` sul **singolo Core fisico responsabile**, così sai subito quale core necessita di un CO meno aggressivo (es. da `-30` a `-25`).

---

## 8. RyzenPilot AI & Cloud Fleet — Machine Learning Adattivo

![RyzenPilot AI & Cloud](docs/screenshots/07_ryzenpilot_ai_cloud.png)

**A cosa serve:** usare il Machine Learning per trovare configurazioni stabili più velocemente e confrontare la qualità del tuo silicio con la community.

- **Online SGD Learning (locale):** ogni volta che esegui Auto-Tuner CO, All-Core OC o Gaming OC, il modello locale impara come reagisce ogni singolo core del tuo processore a frequenza, tensione e WHEA, affinando le predizioni CO e il **Rischio WHEA %** per core.
- **Silicon Lottery Score (`/100`):** valuta la qualità del tuo esemplare di silicio rispetto alla media del modello.
- **Cloud Fleet Anonimo (Opt-In):** sincronizza statistiche aggregate 100% anonime (nessun dato personale, nessun seriale, nessuna telemetria invasiva) per migliorare i punti di partenza di tutte le CPU Ryzen. Puoi ispezionare l'anteprima del JSON anonimo in basso a destra.

---

## 9. Enthusiast Lab (PRO) — Area Sperimentale con Adattamento Automatico CPU

### 9a. Schermata Disclaimer di Sicurezza (Blocco Iniziale)

![Enthusiast Lab Disclaimer](docs/screenshots/08a_enthusiast_disclaimer.png)

Per proteggere gli utenti meno esperti, l'area **Enthusiast Lab** è bloccata di default dietro un **disclaimer esplicito di responsabilità**. Solo dopo aver spuntato la casella e cliccato **"Ho compreso i rischi — Sblocca Enthusiast Lab"** vengono esposti i controlli sperimentali (ribbloccabili in qualsiasi momento con `🔒 Blocca Sezione`).

### 9b. Strumenti Enthusiast Sbloccati (filtrati automaticamente per la tua CPU!)

![Enthusiast Lab Sbloccato](docs/screenshots/08b_enthusiast_lab.png)

> **Adattamento automatico per serie CPU:** RyzenTuner controlla quale processore hai installato e **nasconde automaticamente i moduli inutili o non supportati** dalla tua piattaforma!  
> Ad esempio, su un **Ryzen 5 5600 (Zen 3 • 1 CCD • DDR4 • No iGPU)** nasconde automaticamente *Zen 5 Curve Shaper 15-punti* (solo Ryzen 9000), *CCD1 Asimmetrico* (solo CPU 2-CCD), *X3D Smart Parking* (solo Dual-CCD X3D come 7950X3D/9950X3D) e *iGPU Radeon Tuner* (solo APU / AM5 con iGPU).

Ecco a cosa serve ogni modulo dell'Enthusiast Lab:

1. **BIOS / SMU Live Sync & CPPC Hotspot:** legge in tempo reale i valori di Curve Optimizer, FMax, PBO Scalar e Hotspot CCD attualmente attivi nella CPU, permettendoti di importare i CO del BIOS direttamente nel profilo corrente.
2. **Auto-Calibrazione LLC / VRM Advisor (10s):** esegue un test controllato di 10 secondi (3s Idle → 7s Carico Multi-Core), misura il **Vdroop reale (`mV`)** e l'**impedenza VRM (`mΩ`)**, e ti consiglia esattamente quale livello **LLC (Load-Line Calibration)** impostare nel BIOS (es. ASUS Level 3 / MSI Mode 4 / Gigabyte High) per guadagnare stabilità o MHz extra.
3. **RAM Timings & Infinity Fabric Analyzer (stile ZenTimings):** legge dal controller di memoria (IMC) frequenza reale (`MHz` su DDR4, `MT/s` su DDR5 — sempre normalizzata rispetto al `MCLK` fisico), timing primari e secondari (`tCL`, `tRCD`, `tRP`, `tRAS`, `tRC`, `tRFC`), latenza stimata (`ns`) e stato **1:1 SYNC** vs **DESYNC**, segnalandoti subito eventuali colli di bottiglia RAM in gaming.
4. **Curva V/F Interattiva:** grafico live che sovrappone la curva tensione/frequenza **Stock** (ciano tratteggiata), quella **Tuned CO/OC** (arancione) e l'**area rossa di Clock Stretching / Vdroop**.
5. **Zen 5 Curve Shaper Live 15-Punti *(visibile solo su Ryzen 9000)*:** matrice `5 bande di frequenza × 3 fasce di temperatura` applicabile live da Windows senza riavviare.
6. **Overclock Per-Core & CCD *(visibile solo su CPU sbloccate; campo CCD1 visibile solo su 2-CCD)*:** imposta frequenze mirate su CCD0, CCD1 (su Ryzen 9) o su un singolo core fisico, sempre entro i limiti sicuri `RyzenSafetyEnvelope`.
7. **DCFR Idle/C-State Tester & IPC Clock-Stretch Guard:**
   - **IPC Clock-Stretch Guard:** misura il throughput IPC reale a ogni step dell'Auto-Tuner CO e blocca l'undervolt appena le prestazioni reali iniziano a scendere (evitando il falso `-30` che perde FPS).
   - **Test DCFR Idle/C-State:** lancia micro-impulsi rapidi alternati a sleep profondo per scovare crash WHEA-18 a basso carico.
8. **App-Aware Auto Profile Switcher *(+ X3D Smart Parking solo su Dual-CCD X3D)*:** rileva in background l'avvio dei giochi (lista precaricata + eseguibili `.exe` personalizzabili) passando automaticamente da **Eco/Silenzioso** sul desktop a **`ALL (GAME)`** / **`1T-4T`** in gioco e **`ALL (AVX2)`** in rendering. Sui Dual-CCD X3D isola i giochi sul CCD0 con 3D V-Cache.
9. **Gaming Micro-HUD Overlay & Silicon Lottery Certificate:**
   - **Gaming Micro-HUD:** micro-barra trasparente click-through in alto a sinistra (zero ruba-focus, zero impatto FPS) con Profilo, Clock, Vdroop, Tctl, PPT e Limiter live.
   - **Silicon Lottery Certificate (`.png`):** genera una card grafica `1200×675` firmata **Hypekagest © 2026** con Silicon Score, mappa CO per core, impedenza VRM, punteggi SC/MC, percentile Cloud Fleet e hash di verifica **SHA-256**.
10. **iGPU Radeon Curve Optimizer & Boost Tuner *(visibile solo su APU e CPU AM5 con iGPU)*:** tuning sicuro della grafica integrata Radeon (`GPU CO -30..+15`, `GFX Boost` max 3000 MHz @ 1.25 V).

---

## 10. DRAM OC Lab — Overclock RAM, Timing, XMP / EXPO & Machine Learning

![DRAM OC Lab](docs/screenshots/10_dram_oc_lab.png)

- **Sezione separata con Disclaimer dedicato:** supporta piattaforme **DDR4 (AM4, in `MHz`, tetto daily sicuro `≤ 1.42V`)** e **DDR5 (AM5, in `MT/s`, tetto daily sicuro `≤ 1.40V` senza ventola RAM dedicata)**.
- **Rilevamento automatico chip RAM (SPD EEPROM via PawnIO + fallback SMBIOS):** identifica marca, Part Number, Rank (`1R`/`2R`) e chip reale (Samsung B-Die vs C-Die, SK Hynix CJR/DJR/A-Die/M-Die, Micron Rev.E/B) e **seleziona automaticamente il preset sicuro consigliato** per i tuoi banchi!
- **Preset Web / Community + XMP / EXPO integrati:**
  - *DDR4:* XMP/DOCP Safe Sub-Timings, Samsung B-Die 3600/3800 CL14, SK Hynix CJR 3600 CL16, SK Hynix DJR 3800 CL16, Micron Rev.E/B 3800 CL16.
  - *DDR5:* AMD EXPO 6000 CL30 1:1, **Buildzoid Easy Timings (SK Hynix A-Die tRFC 416 / tREFI 50000 & M-Die tRFC 496)**, A-Die 6200 CL28 Competitive, Samsung B-Die DDR5, Micron Safe.
- **DRAM AI (Online SGD ML):** calcola stabilità stimata %, guadagno in latenza (`-ns`) e `+1% Low FPS`, proponendo una variante calibrata e apprendendo dai tuoi test locali.
- **Test Stabilità & Benchmark Banda/Latenza (128 MB fuori L3):** misura Read/Write/Copy GB/s, latenza reale pointer-chasing (`ns`) e verifica walking-bit anti-errori + export **Scheda BIOS `.txt`** e **`.json`**.

---

## 11. AMD Radeon GPU Lab — Esclusivo RX 6000 / 7000 / 9000 (RDNA 2 / 3 / 4)

![AMD Radeon GPU Lab](docs/screenshots/11_radeon_gpu_lab.png)

- **Supporto rigorosamente limitato a:** **AMD Radeon RX 6000 (RDNA 2)**, **RX 7000 (RDNA 3)** e **RX 9000 (RDNA 4: RX 9060 / 9070 / 9070 XT)**. Schede NVIDIA, Intel o AMD precedenti non vengono toccate.
- **Funzioni Cutting-Edge:**
  - Telemetria live **AMD ADL Overdrive8** (`atiadlxx.dll`, Zero-WinRing0).
  - **Monitor Salute Pasta Termica (`Hotspot ΔT = Hotspot − Edge`):** avvisa se `ΔT > 25 °C` (possibile pump-out).
  - **RDNA AI Sweet-Spot & Rilevatore Regressione VRAM ECC:** calibra Undervolt (`mV` su RDNA 2/3, `-mV` offset su RDNA 4), Min/Max Clock, **VRAM Fast Timing**, Power Limit e Zero-RPM.
  - **Applicazione LIVE via AMD ADL2 Overdrive8** (`⚡ Applica Live GPU` + `↺ Ripristina Stock GPU`) + **Export Profilo AMD Adrenalin (`.xml`)**.
  - **Test Stabilità GPU & Auto-Tuner Undervolt con Addestramento AI Automatico:** auto-rileva (o scarica in 1 click) **Unigine Superposition**, **FurMark 2** o **Unigine Heaven**, monitora **Hotspot**, **Hotspot ΔT** e **Driver Timeout TDR 4101**, ripristina Stock in caso di pericolo e addestra automaticamente la Radeon AI.

---

## 12. Guida Integrata & Percorso Consigliato Passo-Passo

![Guida Completa Integrata](docs/screenshots/09_guida_completa.png)

La stessa guida riassunta è sempre consultabile anche **dentro l'applicazione** cliccando su **`📖 Guida Completa`** nella barra laterale.

### Ordine consigliato per configurare il PC in 15 minuti
1. Vai su **PawnIO, Power & WHEA** e verifica che in alto compaia **`SMU LIVE ATTIVO`**.
2. Vai su **Auto-Tuner CO** → scegli **Bilanciato** (carico `GamingSim`) → avvia **Avvia Auto-Tuner Adattivo**. Alla fine verrà creato automaticamente il tuo `Auto-Tuner Profile`.
3. *(Opzionale per stabilità 100% in idle)* Nell'**Enthusiast Lab**, lancia il test **DCFR Idle / C-State** per accertarti che nessun core crashi a basso carico.
4. Vai su **Hybrid & Manual OC** → scegli lo step (`25` o `50 MHz`) e clicca **Crea Profilo Gaming OC Auto** (preserva i tuoi CO verificati e aggiorna `ALL (GAME)`, `1T-4T`, `5T-8T`).
5. Vai su **Benchmark & Grafici** e lancia un benchmark **Prima vs Dopo** per verificare il guadagno reale SC/MC.
6. Nell'**Enthusiast Lab**, fai il test **Auto-Calibrazione LLC (10s)** e controlla il **RAM Timings Analyzer** per eventuali ottimizzazioni BIOS extra.
7. Attiva **Avvio Automatico Windows** (in *PawnIO, Power & WHEA*) oppure esporta la **Guida BIOS `.txt`** (in *BIOS & Profili*) per rendere permanenti i valori nel BIOS!

---
*RyzenTuner v5.0.1 — Sviluppato da **Hypekagest © 2026**. Tutti i diritti riservati.*
