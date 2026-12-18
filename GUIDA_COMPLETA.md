# 📖 Guida Completa a RyzenTuner `v5.1.8` — Spiegata Semplice (anche da Zero!)

**Autore:** Hypekagest © 2026 — Tutti i diritti riservati. Vietata la distribuzione senza consenso.  
**Architettura:** 100% Zero-WinRing0 (Driver **PawnIO** firmato Microsoft + **AMD ADLX** nativo).  
**Compatibilità:** CPU AMD Ryzen 3000 / 5000 / 7000 / 8000G / 9000 (inclusi X3D) • RAM DDR4 / DDR5 • GPU AMD Radeon **RX 6000 / 7000 / 9000** (RDNA 2 / 3 / 4).

> **Hai poca o nessuna esperienza di overclock?** Perfetto: questa guida è pensata proprio per te! Ogni termine tecnico, bottone e cursore è spiegato in italiano semplice, dicendoti **cos'è**, **a cosa serve** e **se ti conviene toccarlo oppure no**.

---

## 🧭 0. Dizionario Facile ("Dal Nerd all'Italiano")

| Termine | Cosa significa in parole povere |
|---|---|
| **Undervolt / Curve Optimizer (CO)** | Dai alla CPU la **stessa (o maggiore) velocità usando meno corrente**. Risultato: PC più fresco, ventole più silenziose e FPS più alti/stabili. Un valore negativo (es. `-20` o `-30`) significa "meno corrente". È il tuning più sicuro ed efficace sui Ryzen! |
| **PBO2 (Precision Boost Overdrive 2)** | Il "turbo automatico" intelligente di AMD. Alza la frequenza da solo finché temperatura e corrente lo permettono. Con **PBO2 + CO** ottieni il massimo nei giochi senza rischiare. |
| **Overclock (OC)** | Spingere la CPU o la GPU a girare più veloce (più MHz) del valore di fabbrica. |
| **MHz / GHz** | La velocità del processore o della scheda video (es. `4650 MHz = 4,65 GHz`). Più è alto, più è veloce — ma solo se resta stabile! |
| **Vcore / VID (Volt o mV)** | La tensione elettrica (es. `1,200 V` = `1200 mV`). **VID** è quanto la CPU *chiede*; **Vcore** è quanto arriva *davvero* al chip. |
| **Vdroop & VRM / LLC** | Sotto sforzo il voltaggio scende leggermente: quella differenza (`VID − Vcore`, es. `-25 mV`) è il **Vdroop**. È normale e sano se sta tra `15` e `45 mV`. **VRM** sono i circuiti sulla scheda madre che alimentano la CPU; **LLC** (Load-Line Calibration) è l'impostazione del BIOS che regola quanto scende quel voltaggio. |
| **PPT / TDC / EDC** | I 3 "rubinetti" di potenza della CPU: **PPT** = Watt massimi, **TDC** = corrente continua (Ampere), **EDC** = picco istantaneo di corrente. |
| **Tctl** | La temperatura reale della CPU (sotto gli `80°C` in gioco è ottima; RyzenTuner ferma automaticamente i test se sale troppo). |
| **WHEA (Event ID 18 / 19)** | Un "campanello d'allarme" di Windows che indica che un core ha fatto un errore di calcolo (di solito perché l'undervolt è troppo spinto). Se appare un WHEA, basta tornare indietro di 1 passo (es. da `-30` a `-25`). |
| **Clock Stretching** | Quando la CPU sembra andare a `4650 MHz` ma per mancanza di corrente lavora "a vuoto" come se andasse a `4200 MHz`. RyzenTuner lo scopre da solo! |
| **FCLK / UCLK / MCLK (1:1)** | Le 3 velocità interne della RAM e del bus Ryzen. Quando sono sincronizzate **1:1 (SYNC)** hai la minima latenza nei giochi (meno stuttering / 1% Low FPS più alti). |
| **XMP / EXPO** | Il profilo "pronto all'uso" salvato dentro le stecche RAM (si attiva nel BIOS con 1 click per farle andare alla velocità scritta sulla scatola). |
| **Timing RAM (tCL, tRFC, tFAW...)** | I "tempi di attesa" della memoria RAM. Più sono bassi (entro limiti stabili), più la RAM risponde in fretta. |
| **VDIMM / VSoC** | Le tensioni della RAM (`VDIMM`) e del controller memoria dentro la CPU (`VSoC`). RyzenTuner le blocca **sempre** in zona sicura daily (`DDR4 ≤ 1,42V`, `DDR5 ≤ 1,40V`). |
| **Hotspot ΔT (GPU)** | La differenza tra la temperatura media della GPU (**Edge**) e il punto più caldo del chip (**Hotspot**). Se `ΔT < 20°C` la pasta termica è sana; se supera `28°C` potrebbe essere secca/consumata (*pump-out*). |
| **Zero-RPM (GPU)** | Funzione che **ferma completamente le ventole (`0 RPM`)** quando la scheda video è fredda/sul desktop per avere zero rumore. Appena giochi ripartono da sole! |
| **TDR (Event ID 4101)** | Quando la scheda video ha un overclock/undervolt instabile, lo schermo diventa nero per 2 secondi e Windows riavvia il driver grafico senza rompere nulla. |
| **PawnIO** | Driver gratuito firmato Microsoft che permette a RyzenTuner di leggere e applicare i valori reali sulla CPU senza usare vecchi driver bloccati da Windows. |
| **ADLX** | Libreria ufficiale AMD integrata nei driver Adrenalin che permette a RyzenTuner di applicare e leggere dal vivo frequenze, voltaggi e ventole delle Radeon RX 6000/7000/9000. |
| **Clear CMOS** | Procedura semplicissima sulla scheda madre (tasto sul retro o togliere per 1 minuto la batteria tonda a PC spento) che riporta il BIOS ai valori di fabbrica se sbagli un timing RAM nel BIOS e il PC non si avvia. **Non rompe mai niente!** |

---

## 🚀 1. Percorso Guidato "Primi 10 Minuti" (Se parti da Zero!)

Non serve toccare tutto subito! Segui questi **5 passi semplici e sicuri**:

1. **Installa PawnIO (1 sola volta):** vai su **🛡 PawnIO, Power & WHEA** → clicca **Installa PawnIO** (se non l'hai già fatto dall'Installer) → riavvia RyzenTuner come Amministratore. In alto a sinistra vedrai il badge verde **`SMU LIVE ATTIVO`**.
2. **Ottimizza la CPU in automatico:** vai su **🎯 Auto-Tuner CO** → lascia il profilo di default **`GamingSim`** → premi **Avvia Auto-Tuner CO**. Il programma testa un core alla volta, trova l'undervolt perfetto per il tuo processore e salva tutto automaticamente in **`Auto-Tuner Profile`**.
3. **Crea il profilo Gaming OC (opzionale):** vai su **🔥 Hybrid & Manual OC** → premi **Avvia Gaming OC Auto** (o lascia **Hybrid OC** su `ON` se vuoi che passi automaticamente tra gaming e lavori pesanti).
4. **Ottimizza la GPU AMD Radeon (se hai una RX 6000 / 7000 / 9000):** vai su **🎮 Radeon GPU Lab** → accetta il disclaimer → premi **🧠 Calcola Sweet-Spot RDNA AI** → premi **⚡ Applica Live (ADLX Verificato)**. Verifica nel banner verde che i valori siano applicati!
5. **Attiva l'Overlay in gioco (opzionale):** vai su **⚙ Impostazioni & HUD** → attiva **Gaming Micro-HUD Live** e spunta solo le metriche che vuoi vedere mentre giochi (es. Clock CPU, Temp CPU, Clock GPU, Temp GPU).

> **💡 Sicurezza:** tutte le modifiche fatte *live* in Windows spariscono se riavvii il PC (a meno che non attivi l'Avvio Automatico con protezione anti-bootloop). Premere **Ripristina Stock** riporta subito tutto di fabbrica!

---

## 🖥️ 2. Barra Superiore (Sempre Visibile in Ogni Schermata)

### I 6 Indicatori Circolari (Gauge)
- **CLOCK PICCO (MHz):** la velocità massima raggiunta in questo istante dal core più veloce.
- **CARICO CPU (%):** quanto sta lavorando la CPU da `0%` (riposo) a `100%` (pieno carico).
- **TEMP TCTL (°C):** temperatura reale del processore (`< 75°C` ottima, `75–85°C` normale sotto carico, `> 88°C` alta).
- **VCORE / VID (V):** tensione elettrica reale applicata alla CPU.
- **PPT POWER (W):** quanti Watt sta consumando la CPU in questo momento.
- **WHEA (14 GG):** conteggio errori hardware negli ultimi 14 giorni. **`0 = Perfetto / Stabile`**.

### La Barra "Pro Telemetry" (Sotto i 6 Gauge)
- **VDROOP LIVE & VRM LLC:** differenza tra tensione richiesta (VID) e tensione reale (Vcore) + resistenza VRM in `mΩ`. Se è verde (`LLC Ottimale`) la scheda madre sta alimentando bene la CPU.
- **CLOCK STRETCHING:** percentuale di "slittamento" del clock. Sotto il `2%` è perfetto; se sale oltre il `5%` l'undervolt è troppo aggressivo e stai perdendo prestazioni silenziosamente.
- **BOTTLENECK LIMITER:** ti dice **cosa sta frenando la CPU adesso**: `LIBERO` (nessun limite), `PPT` (limite Watt), `TDC/EDC` (limite Ampere) o `TERMICO` (temperatura alta).
- **VSOC & INFINITY FABRIC:** tensione del controller RAM e verifica sincronia `1:1 SYNC`.
- **MARGINE TERMICO:** quanti gradi mancano prima del limite termico di sicurezza.
- **EFFICIENZA & VCORE:** rapporto `MHz per Watt` e picchi Min/Max della sessione (tasto **`↺`** per azzerare i picchi).

---

## ⚡ 3. Control Center (Schermata Principale)

![Control Center](docs/screenshots/01_control_center.png)

- **Le 4 Modalità Operative:**
  - **Eco / Stock:** consumi e temperature minimi (ottimo d'estate o su PC silenziosi).
  - **PBO2 + Curve Optimizer *(Consigliata per il 95% degli utenti)*:** il miglior equilibrio tra prestazioni in gioco, temperature basse e zero rischi.
  - **Hybrid OC (P1 ↔ P2):** usa PBO2 quando giochi e passa automaticamente a All-Core OC nei carichi pesanti multi-core.
  - **Manual All-Core OC:** blocca tutti i core a una frequenza e tensione fisse (solo per utenti esperti; bloccato automaticamente sui Ryzen X3D protetti come il 7800X3D).
- **Card Per-Core (Core 0, Core 1, ...):** mostrano frequenza live, carico %, stelle **CPPC (`★ Gold` = core migliori di fabbrica, `☆ Silver` = ottimi)**, pulsanti **`-` / `+`** per regolare il Curve Optimizer del singolo core, stato diagnostico e contatore WHEA per-core.
- **Profiles Table (stile Hydra):** lista dei profili pronti (`1T-4T`, `5T-8T`, `ALL GAME`, `ALL AVX2`, `AUTO-TUNER`, `CUSTOM #1/#2`, `MANUAL OC`). Clicca **`Attiva`** per applicare un profilo all'istante o **`💾 Salva`** per conservarlo.
- **Auxiliary CO Table:** tabella riassuntiva di tutti i core con CO attivo, CO consigliato dall'AI, frequenza massima misurata e stato.
- **Tasti in alto a destra:** **`Ripristina Stock`** (annulla tutto in sicurezza) e **`Applica Live (SMU)`** (invia i valori attuali direttamente alla CPU via PawnIO).

---

## 🎯 4. Auto-Tuner CO (Undervolt Automatico Per-Core)

![Auto-Tuner CO](docs/screenshots/02_autotuner_co.png)

**A cosa serve:** invece di andare a tentativi nel BIOS, trova in automatico il miglior valore di Curve Optimizer (`-5, -10, -15... fino a -30`) per ogni singolo core.

- **Tipo di stress:**
  - **`GamingSim` *(Default consigliato)*:** simula il comportamento reale dei videogiochi (picchi rapidi e cambi di carico).
  - **`DCFR Idle/C-State`:** testa il passaggio tra riposo e carico leggero — trova i rari crash che avvengono sul desktop o guardando YouTube!
  - **`Avx2Heavy / MixedFloatInt / CacheStress`:** carichi più pesanti per chi usa rendering o calcolo intensivo.
- **IPC Clock-Stretch Guard:** se un core inizia a perdere prestazioni reali anche senza crashare, l'Auto-Tuner si ferma automaticamente al punto di massima efficienza.
- **Salvataggio automatico:** a fine test crea automaticamente un profilo chiamato **`Auto-Tuner Profile`** (e poi `2`, `3`...) visibile nel Control Center e salvato tra tutte le versioni.

---

## 🔥 5. Hybrid & Manual OC (All-Core OC & Gaming OC Auto)

![Hybrid & Manual OC](docs/screenshots/03_hybrid_manual_oc.png)

- **Interruttore Hybrid OC (`ON / OFF`):** un solo tasto semplice per attivare/disattivare il cambio automatico tra profilo Gaming e profilo All-Core pesante.
- **Step Frequenza (`25 MHz` / `50 MHz`):** di quanto sale il test a ogni passaggio. `25 MHz` è più preciso, `50 MHz` è più rapido.
- **Auto-Tuner All-Core OC & Gaming OC Auto:**
  - Alza gradualmente la frequenza controllando temperature, stabilità e **Pre-Crash Guard** (intercetta WHEA-19, micro-freeze e Clock Stretching *prima* di una schermata blu).
  - Appena rileva instabilità, torna indietro di **`-25 MHz`**, esegue una **doppia verifica 2/2** alla stessa frequenza e salva automaticamente tutti i profili (`ALL GAME`, `1T-4T`, `5T-8T`, ecc.).
  - **Salvataggio automatico anti-crash:** ad ogni singolo step salva i progressi su disco; se il PC dovesse riavviarsi durante un test spinto, alla riapertura RyzenTuner recupera tutto da solo e ti chiede se riprendere da `-25 MHz` sotto il punto di riavvio!

---

## 📈 6. Benchmark & Grafici Live

![Benchmark & Grafici](docs/screenshots/04_benchmark_grafici.png)

- **Benchmark SC (Single-Core) & MC (Multi-Core):** esegui un test prima di fare modifiche (baseline) e uno dopo il tuning per leggere il guadagno reale in **`Delta %`** (es. `+6,4%`).
- **3 Grafici Live (60 secondi):** andamento in tempo reale di **Clock Medio/Picco**, **Carico CPU %** e **Vdroop (mV) + Temperatura (°C)**.

---

## 🛠 7. BIOS & Profili

![BIOS & Profili](docs/screenshots/05_bios_profili.png)

- **Gestione Profili:** carica, salva, importa o esporta qualsiasi profilo in formato `.json` (tutti i profili vivono nella cartella condivisa `%LOCALAPPDATA%\RyzenTuner\Profiles` così non li perdi mai aggiornando l'app).
- **Guida BIOS / UEFI:** genera una scheda testuale pronta da copiare o stampare (`Esporta .txt`) se vuoi inserire gli stessi valori stabili direttamente nel BIOS della scheda madre in modo permanente.

---

## 🛡 8. PawnIO, Power & WHEA

![PawnIO, Power & WHEA](docs/screenshots/06_pawnio_power_whea.png)

- **PawnIO & ZenStates-Core:** verifica se i moduli live sono attivi e ti permette di installare **PawnIO** con 1 click (driver firmato Microsoft, zero blocchi Windows Defender).
- **Avvio Automatico con Windows (Anti-Bootloop):** applica automaticamente il tuo profilo preferito all'accensione del PC. Include una protezione intelligente: se Windows dovesse crashare durante l'applicazione, al riavvio successivo l'auto-apply viene saltato automaticamente così il PC non rimane mai bloccato!
- **Windows Power Plans:** cambia in 1 click il piano energetico di Windows (*Bilanciato*, *Prestazioni elevate*, *Risparmio energia*).
- **WHEA Event Inspector:** legge il registro eventi di Windows e ti dice esattamente **quale core** ha generato un errore e perché.

---

## 🧠 9. RyzenPilot AI & Cloud Fleet

![RyzenPilot AI & Cloud](docs/screenshots/07_ryzenpilot_ai_cloud.png)

- **Machine Learning Locale (Online SGD):** ogni volta che fai un test o un Auto-Tuner, l'algoritmo impara come si comporta il **tuo** processore (il tuo "silicio") e aggiorna i suggerimenti di Curve Optimizer e frequenza.
- **Silicon Lottery Score (`0–100`):** valuta la qualità del tuo esemplare di CPU rispetto alla media dello stesso modello.
- **Cloud Fleet Anonimo (opzionale):** invia e riceve statistiche completamente anonime (solo modello CPU, offset medi e stabilità — zero dati personali) per migliorare l'AI per tutti gli utenti.

---

## 🧪 10. Enthusiast Lab (PRO)

![Enthusiast Lab PRO](docs/screenshots/08b_enthusiast_lab.png)

Sezione protetta da disclaimer iniziale pensata per utenti avanzati. **Si adatta automaticamente alla tua CPU** (nascondendo ciò che il tuo processore non supporta, es. Zen 5 Curve Shaper appare solo sui Ryzen 9000, CCD1 solo sui Ryzen 9 dual-CCD, iGPU solo sulle CPU con grafica integrata):

- **BIOS/SMU Live Sync:** legge i valori reali di CO/PBO attualmente impostati nel BIOS e li può importare in 1 click.
- **VRM / LLC Advisor (Test 10s):** fa un breve test controllato di 10 secondi, misura il tuo Vdroop reale e ti dice se il livello LLC nel BIOS è perfetto, troppo morbido o troppo aggressivo.
- **RAM IMC Analyzer:** legge la frequenza reale RAM (MHz su DDR4, MT/s su DDR5) e verifica se sei in rapporto `1:1 SYNC`.
- **Curva V/F Interattiva:** grafico visivo che confronta tensione Stock vs Tuned e evidenzia in rosso l'eventuale zona di Clock Stretching.
- **DCFR Idle Stress Tester:** lancia il test specifico per crash a riposo / basso carico.
- **App-Aware Auto Switcher & X3D Smart Parking:** rileva automaticamente quale gioco o programma stai usando (es. Cyberpunk, Blender, Desktop) e cambia profilo CPU da solo!
- **Silicon Lottery Certificate (`.png`):** esporta una card grafica firmata **Hypekagest** con punteggio silicio, mappa CO e firma SHA-256 condivisibile.

---

## 🧬 11. DRAM OC Lab (RAM DDR4 & DDR5 + Editor BIOS)

![DRAM OC Lab](docs/screenshots/10_dram_oc_lab.png)

**A cosa serve:** ottimizzare velocità e timing della memoria RAM (la RAM non si modifica live da Windows, quindi RyzenTuner analizza le tue stecche, calcola i valori sicuri e prepara la scheda esatta da inserire nel BIOS).

- **🔍 Leggi Chip RAM (SPD):** legge i banchi RAM fisici montati nel PC (marca, modello, single/dual rank, tipo di chip come Samsung B-Die, Hynix A-Die/M-Die/CJR, Micron Rev.E) e seleziona automaticamente il preset più adatto!
- **Preset Web / XMP / EXPO + Stabilità AI %:** lista di profili collaudati (XMP sicuro, AMD EXPO, Buildzoid Easy A-Die/M-Die, Samsung B-Die, ecc.) con stima percentuale di stabilità della DRAM AI.
- **✏ Editor Timing BIOS Completo (a sinistra) + ★ Preset Consigliato (a destra):**
  - Puoi inserire o modificare a mano **tutti** i timing come nel BIOS (`Speed`, `FCLK`, `Command Rate 1T/2T`, `UCLK 1:1`, `GDM`, `tCL`, `tRCDRD`, `tRCDWR`, `tRP`, `tRAS`, `tRC`, `tRFC`, `tREFI`, `tRRDS`, `tRRDL`, `tFAW`, `tWTRS`, `tWTRL`, `tWR`, `tRTP`, `tRDRDSCL`, `tWRWRSCL`) e le tensioni (`VDIMM`, `VDDQ`, `VSoC`, `VDDIO`).
  - Accanto vedi sempre il **Preset Consigliato** per confrontare ogni numero, con il bottone **`⬅ Copia Tutto nell'Editor Manuale`**.
  - **Protezione tensioni automatica:** non ti permette mai di salvare tensioni pericolose daily (`DDR4 ≤ 1,42V`, `DDR5 ≤ 1,40V`).
- **⚡ Avvia Test Stabilità & Latenza:** alloca 128 MB fuori dalla cache L3, cerca errori di memoria (bit-error) e misura banda (`GB/s`) e latenza (`ns`) addestrando la DRAM AI.
- **Scheda BIOS in basso:** si aggiorna in tempo reale con i tuoi numeri; puoi copiarla o esportarla in `.txt` / `.json`.

---

## 🎮 12. Radeon GPU Lab (Solo AMD RX 6000 / 7000 / 9000)

![Radeon GPU Lab](docs/screenshots/11_radeon_gpu_lab.png)

Sezione dedicata **esclusivamente** alle schede video AMD **RX 6000 (RDNA 2)**, **RX 7000 (RDNA 3)** e **RX 9000 (RDNA 4)** tramite API nativa **AMD ADLX**. *(Schede NVIDIA, Intel o AMD più vecchie sono escluse in sicurezza.)*

- **Telemetria Live ADLX (in alto):** mostra in tempo reale **Core & VRAM MHz**, **Edge & Hotspot °C**, **Salute Pasta Termica (`ΔT`)**, **Potenza GPU (W) & Voltaggio (mV)**, **Ventole (RPM o Zero-RPM)** e **Carico %**.
- **Banner Verde "Verifica Target Live Driver AMD ADLX":** mostra i valori **realmente attivi dentro AMD Adrenalin** letti dal driver (tasto `🔄 Leggi Driver ADLX` per sincronizzare gli slider).
- **Slider Hardware (calibrati sui limiti reali della tua GPU):**
  - **Min / Max Core Clock (MHz):** imposta l'intervallo di frequenza della GPU (es. `Min 2350 – Max 2500 MHz` per avere FPS più stabili).
  - **Core Voltage Target (mV) / Offset RDNA 4 (-mV):** abbassare leggermente il voltaggio (undervolt GPU) riduce calore, consumi e rumore aumentando spesso le prestazioni!
  - **VRAM Max Frequency (MHz) + VRAM Fast Timing:** velocizza la memoria video; **Fast Timing** riduce la latenza della VRAM migliorando gli FPS.
  - **Power Limit (%):** aumenta il margine di Watt disponibili (`+10%` o `+15%`) così la GPU non taglia le frequenze sotto sforzo.
  - **Zero-RPM Silenzioso:** tiene le ventole ferme sul desktop; si disattiva da solo se scegli la velocità fissa.
- **Curva Ventole Interattiva sul Grafico + Velocità Fissa:**
  - **Trascina direttamente col mouse i 5 pallini sul grafico** per decidere a quanti gradi (°C) devono girare più forte le ventole (`%`), oppure usa i 3 preset **🍃 Silenziosa**, **⚖ Bilanciata**, **❄ Gaming**. La linea azzurra verticale mostra la temperatura attuale della GPU.
  - **🔒 Velocità Ventola Fissa (1 solo slider):** se vuoi bloccare le ventole a una percentuale fissa (es. `55%`), sposta quell'unico slider (trascinare un pallino sul grafico ti riporta subito in modalità curva).
- **Azioni principali:**
  - **`⚡ Applica Live (ADLX Verificato)`:** applica tutto subito alla GPU e verifica la risposta reale del driver.
  - **`↺ Ripristina Stock GPU`:** riporta subito la scheda video alle impostazioni di fabbrica.
  - **`🧠 Calcola Sweet-Spot RDNA AI`:** propone un profilo bilanciato/ottimizzato per la tua scheda.
  - **`⬇ Esporta Adrenalin (.xml)`:** salva il profilo in formato `.xml` importabile anche in AMD Software: Adrenalin.
- **Test Stabilità & Auto-Tuner GPU (+ Margine Gaming `+30 mV`):** rileva automaticamente (o scarica in 1 click) **Unigine Superposition**, **FurMark 2** o **Heaven**, applica le impostazioni live, controlla temperature ed eventuali crash driver (`TDR 4101`), trova automaticamente l'undervolt stabile aggiungendo **+30 mV di margine anti-transitori per i giochi reali**, e addestra la **Radeon AI** da solo!
- **🛡 Game Crash Guard (Auto-Cura in Gioco — CPU & GPU):** attivo di default in background! Se un gioco reale dovesse provocare un crash driver GPU (`TDR 4101`) o un errore CPU (`WHEA 18/19`), RyzenTuner lo intercetta, ammorbidisce automaticamente il profilo (`+15 mV` / `-25 MHz` GPU + disattiva Fast Timing, oppure `CO +4` sul singolo core CPU), aggiorna l'AI e salva il profilo stabilizzato!

---

## ⚙ 13. Impostazioni, Overlay Micro-HUD & Aggiornamento Automatico

![Impostazioni & HUD](docs/screenshots/12_impostazioni_hud.png)

### Gaming Micro-HUD Overlay (Always-On-Top)
Una barra leggera (stile Radeon Metrics) che **resta sempre sopra applicazioni, browser e giochi Borderless** senza mai rubare il focus o bloccare i click del mouse:
- **Preset rapidi:** **Barra Completa** (orizzontale in alto), **Radeon Verticale** (riquadro verticale in alto a destra), **Minimale** (solo Clock e Temp CPU/GPU).
- **Personalizzazione completa:** scegli posizione (5 punti sullo schermo), layout Orizzontale/Verticale, opacità sfondo (`40–95%`), dimensione testo (`10–15 pt`) e spunta singolarmente quali metriche **CPU** e **GPU** mostrare.

### 🔄 Aggiornamento Automatico (GitHub Releases)
- All'avvio RyzenTuner controlla silenziosamente se esiste una nuova versione pubblicata su `Hypekagest/RyzenTuner`.
- Se c'è un aggiornamento, compare in alto un **banner verde** con **`⬇ Scarica e Aggiorna Ora`** (puoi anche controllarlo manualmente qui cliccando **`🔄 Controlla Aggiornamenti Ora`**).
- Al click, RyzenTuner scarica la nuova versione, verifica l'integrità dello ZIP, aggiorna tutti i file **mantenendo intatti tutti i tuoi profili e impostazioni** e si **riavvia da solo** aggiornato!

---

## ❓ 14. Domande Frequenti (Niente Panico!)

1. **Durante un test spinto il PC si è riavviato: ho rotto qualcosa?**  
   **NO!** Le CPU Ryzen e le GPU Radeon moderne hanno protezioni hardware istantanee. Un riavvio durante un test significa semplicemente che quel voltaggio era troppo basso (o la frequenza troppo alta) per restare stabile. Al riavvio RyzenTuner ripristina e recupera automaticamente l'ultimo step stabile.
2. **Ho impostato la VRAM GPU a `2150 MHz`, ma sul desktop leggo `19xx MHz` o meno: funziona?**  
   **SÌ!** Sul desktop la scheda video abbassa le frequenze per risparmiare corrente. Controlla il banner verde **Verifica Target Live Driver AMD ADLX** (se dice `VRAM Target 2150 MHz` è attivo!) e appena avvii un gioco o Superposition la vedrai salire subito a `~2136–2150 MHz`.
3. **Le ventole GPU segnano `0 RPM (Zero-RPM)`: sono rotte?**  
   **NO!** È la modalità silenziosa Zero-RPM: sotto i ~55–60°C le ventole Radeon stanno ferme apposta. Se vuoi vederle girare subito, attiva **`🔒 Velocità Ventola Fissa`** (es. `45%`) e premi **`Applica Live (ADLX Verificato)`**.
4. **Perché alcune opzioni in Enthusiast Lab non compaiono sul mio PC?**  
   RyzenTuner nasconde automaticamente le funzioni che la tua CPU non possiede fisicamente (es. *Zen 5 Curve Shaper* compare solo sui Ryzen 9000, *CCD1* solo sui Ryzen 9 con 2 chiplet, *iGPU* solo sulle CPU con grafica integrata).
5. **Se cambio versione o aggiorno RyzenTuner perdo i miei profili salvati?**  
   **NO!** Tutti i profili, la tabella profili, i pesi AI e le impostazioni HUD sono salvati nella cartella condivisa `%LOCALAPPDATA%\RyzenTuner\Profiles` e restano sempre intatti.
