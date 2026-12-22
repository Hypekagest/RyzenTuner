# Guida Distribuzione Winget & Rimozione Avviso Windows SmartScreen

## 1. Pubblicare RyzenTuner su `winget` (`winget install Hypekagest.RyzenTuner`)
I manifest ufficiali pronti per Microsoft `winget-pkgs` si trovano in `packaging/winget/` e vengono aggiornati automaticamente con versione e SHA-256 a ogni release.

### Procedura rapida (1 volta sola, poi `wingetcreate update` in 1 comando):
1. Pubblica la release GitHub (`v5.1.29`) con allegato `RyzenTuner-Setup-v5.1.29.exe`.
2. Valida i manifest in locale con winget:
   ```powershell
   winget validate --manifest f:\src\RyzenTuner\packaging\winget
   ```
3. Invia la Pull Request al repository ufficiale `microsoft/winget-pkgs` nella cartella:
   `manifests/h/Hypekagest/RyzenTuner/5.1.29/`
   oppure usa lo strumento ufficiale Microsoft:
   ```powershell
   winget install Microsoft.WingetCreate
   wingetcreate submit f:\src\RyzenTuner\packaging\winget
   ```
4. Una volta approvata la PR (di solito in 1–24 ore), chiunque su Windows 10/11 potrà installare o aggiornare RyzenTuner con:
   ```powershell
   winget install Hypekagest.RyzenTuner
   ```

---

## 2. Azzerare il popup Windows SmartScreen ("PC protetto da Windows")
Windows SmartScreen mostra un avviso blu sui file `.exe` non firmati con un certificato Authenticode fidato. Hai due strade ufficiali:

### Opzione A (Gratuita per Open Source) — **SignPath Foundation**
1. Richiedi l'iscrizione gratuita su [SignPath Foundation](https://signpath.org/) (progetti Open Source con licenza MIT su GitHub).
2. Collega il workflow `.github/workflows/release.yml` a SignPath: ogni tag `v*` firmerà automaticamente `RyzenTuner.exe`, `RyzenTuner.SmuHost.exe` e `RyzenTuner-Setup-v*.exe` con certificato EV/OV fidato da Windows SmartScreen.

### Opzione B (Azure Trusted Signing — ~9 $/mese)
1. Attiva **Microsoft Trusted Signing** su Azure (identità verificata).
2. Firma i binari nel pipeline GitHub Actions con `azure/trusted-signing-action@v0`: reputazione SmartScreen immediata fin dal primo download!

---

## 3. Proteggere il Cloudflare Worker Watchdog con Token Segreto
Nel tuo Cloudflare Dashboard → **Workers & Pages** → il tuo Worker → **Settings → Variables and Secrets → Add Secret**:
- **Name:** `ADMIN_READ_TOKEN`
- **Value:** una stringa casuale lunga (es. 32 caratteri)

Da quel momento:
- Le app degli utenti continueranno a inviare telemetria anonima (`POST /submit`, `POST /watchdog/ingest`) senza modifiche (protette da rate-limit 60 req/min).
- Solo tu potrai leggere `GET /watchdog/feed?token=<TUO_TOKEN>` (oppure con header `Authorization: Bearer <TUO_TOKEN>`).
