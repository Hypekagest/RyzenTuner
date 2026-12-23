# Security Policy — RyzenTuner by Hypekagest

## Official Distribution (Anti-Fake-Repo & Anti-Cryptominer Notice)
The **only** official source and release channel for RyzenTuner is:
- **Repository:** `https://github.com/Hypekagest/RyzenTuner`
- **Releases:** `https://github.com/Hypekagest/RyzenTuner/releases`

Do **not** download RyzenTuner binaries from mirrors, YouTube descriptions, cracked/repackaged archives, or look-alike GitHub forks — bots frequently clone popular hardware tools to bundle cryptominers or credential stealers.

## Supply-Chain & Integrity Defenses Built Into RyzenTuner
1. **Zero Third-Party NuGet Dependencies:** `RyzenTuner.csproj` ships with zero external `<PackageReference>` packages, eliminating NuGet typosquatting and dependency-confusion supply-chain attacks.
2. **Signed Auto-Updater (ECDSA P-256 + SHA-256, Fail-Closed):** Starting with `v5.1.35`, the built-in Auto-Updater verifies **both**:
   - an offline **ECDSA P-256 cryptographic signature** (`checksums.txt.sig`) against the maintainer's public key embedded in the binary, and
   - the **SHA-256 hash** of the downloaded archive in `checksums.txt`.
   Even if a GitHub account were compromised, unsigned or tampered packages are automatically rejected and deleted.
3. **Zero-WinRing0 Privileged Boundary & Binary Pinning:** Hardware SMU access uses the Microsoft-signed **PawnIO** driver (verified via Windows `WinVerifyTrust` Authenticode) and a SHA-256 pinned `ZenStates-Core.dll` loaded exclusively inside RyzenTuner's own installation directory.
4. **Anti-Poisoning Cloud Fleet ML Guards:** Remote community priors are strictly deserialized as numeric JSON (never executable code), clamped to safe physical hardware envelopes, outlier-filtered, and weight-capped so Sybil/bot floods cannot override curated silicon baselines.
5. **Automated Anti-Trojan-Source & Anti-Miner Tests:** Every build runs automated scans across all source, script, and workflow files to block hidden Unicode bidirectional/zero-width smuggling, cryptominer signatures, unpinned GitHub Actions, and accidental private-key leaks.

## Reporting a Vulnerability
If you discover a security issue (privilege escalation, unsafe hardware write, updater flaw, or supply-chain concern), please report it privately via **GitHub Security Advisories** on `Hypekagest/RyzenTuner` rather than opening a public issue.
