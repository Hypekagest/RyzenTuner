using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace RyzenTuner.Services;

public sealed class ProfileBackupSummary
{
    public bool Success { get; init; }
    public int FileCount { get; init; }
    public string ArchivePath { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// 1-Click Full Backup &amp; Restore (.zip) for ALL RyzenTuner user data:
/// CPU Tuning Profiles, Profiles Table, DRAM &amp; Radeon AI states, HUD &amp; App Settings.
/// Protected against Zip-Slip path traversal and skips transient/telemetry files.
/// </summary>
public sealed class ProfileBackupService
{
    private static readonly string[] ExcludedPrefixes =
    {
        "fleet_submission_",
        "pending_crash",
        "_pending_crash",
        "session_blackbox",
        "_session_blackbox",
        "tuning_checkpoint",
        "_tuning_checkpoint",
        "_os_gaming_backup"
    };

    public static ProfileBackupSummary ExportBackupZip(string profilesDirectory, string destinationZipPath)
    {
        string tmpZipPath = destinationZipPath + ".tmp";
        try
        {
            if (string.IsNullOrWhiteSpace(profilesDirectory) || !Directory.Exists(profilesDirectory))
            {
                return new ProfileBackupSummary { Success = false, Message = "Cartella profili non trovata." };
            }

            string? destDir = Path.GetDirectoryName(destinationZipPath);
            if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);
            if (File.Exists(tmpZipPath)) File.Delete(tmpZipPath);

            var files = Directory.GetFiles(profilesDirectory, "*.json", SearchOption.TopDirectoryOnly)
                .Where(f =>
                {
                    string name = Path.GetFileName(f);
                    return !ExcludedPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                })
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (files.Count == 0)
            {
                return new ProfileBackupSummary { Success = false, Message = "Nessun file profilo o impostazione trovato da salvare." };
            }

            // P2-08: Transactional export — write to temp archive first, replace destination ONLY after full success!
            using (var zip = ZipFile.Open(tmpZipPath, ZipArchiveMode.Create))
            {
                foreach (string file in files)
                {
                    zip.CreateEntryFromFile(file, Path.GetFileName(file), CompressionLevel.Optimal);
                }

                var metaEntry = zip.CreateEntry("_backup_manifest.json", CompressionLevel.Optimal);
                using var sw = new StreamWriter(metaEntry.Open());
                sw.Write(JsonSerializer.Serialize(new
                {
                    App = "RyzenTuner by Hypekagest",
                    Version = AutoUpdateService.GetCurrentAppVersion(),
                    ExportedAtUtc = DateTime.UtcNow,
                    FileCount = files.Count
                }, new JsonSerializerOptions { WriteIndented = true }));
            }

            File.Move(tmpZipPath, destinationZipPath, overwrite: true);

            return new ProfileBackupSummary
            {
                Success = true,
                FileCount = files.Count,
                ArchivePath = destinationZipPath,
                Message = $"✓ Backup completo salvato ({files.Count} file: profili CPU, Profiles Table, DRAM/GPU AI e HUD)."
            };
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmpZipPath)) File.Delete(tmpZipPath); } catch { }
            return new ProfileBackupSummary { Success = false, Message = $"Errore durante il backup: {ex.Message}" };
        }
    }

    /// <summary>
    /// P2-08 (T18): Semantic schema validation per RyzenTuner config/profile file type.
    /// Rejects valid JSON documents whose structure does not match the target file contract.
    /// </summary>
    private static bool ValidateSemanticSchema(string fileName, JsonElement root, out string error)
    {
        error = string.Empty;
        string lower = fileName.ToLowerInvariant();
        if (lower is "_profiles_table.json" or "_benchmarks.json" or "_app_rules.json")
        {
            if (root.ValueKind != JsonValueKind.Array)
            {
                error = $"Schema non valido per '{fileName}': atteso array JSON.";
                return false;
            }
            return true;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            error = $"Schema non valido per '{fileName}': atteso oggetto JSON.";
            return false;
        }

        if (lower.StartsWith("profile_", StringComparison.Ordinal) ||
            (!lower.StartsWith("_", StringComparison.Ordinal) && lower.EndsWith(".json", StringComparison.Ordinal)))
        {
            if (!root.TryGetProperty("Name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(nameProp.GetString()))
            {
                error = $"Schema profilo non valido per '{fileName}': campo 'Name' mancante o vuoto.";
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// P2-08: Preserves local Cloud/Watchdog/telemetry opt-in choices when importing _settings.json
    /// unless the caller explicitly requests overwriting them.
    /// </summary>
    private static string PreserveLocalSharingPreferences(string incomingSettingsJson, string existingSettingsPath)
    {
        if (!File.Exists(existingSettingsPath)) return incomingSettingsJson;
        try
        {
            var localSettings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(existingSettingsPath));
            var incomingSettings = JsonSerializer.Deserialize<AppSettings>(incomingSettingsJson);
            if (localSettings == null || incomingSettings == null) return incomingSettingsJson;

            incomingSettings.CloudFleetOptIn = localSettings.CloudFleetOptIn;
            incomingSettings.AutoWatchdogTelemetryEnabled = localSettings.AutoWatchdogTelemetryEnabled;
            incomingSettings.CloudCollectorUrl = localSettings.CloudCollectorUrl;
            incomingSettings.PendingApplyGuard = false;
            incomingSettings.LastAutoApplyUtc = localSettings.LastAutoApplyUtc;
            return JsonSerializer.Serialize(incomingSettings, new JsonSerializerOptions { WriteIndented = true });
        }
        catch
        {
            return incomingSettingsJson;
        }
    }

    public static ProfileBackupSummary ImportBackupZip(
        string sourceZipPath,
        string targetProfilesDirectory,
        bool overwriteTelemetryPreferences = false,
        Action<string>? beforeCommitSingleFileHook = null)
    {
        string nonce = Guid.NewGuid().ToString("N")[..12];
        string stageDir = Path.Combine(targetProfilesDirectory, $".import_stage_{nonce}");
        string rollbackDir = Path.Combine(targetProfilesDirectory, $".import_rollback_{nonce}");
        var replacedFiles = new List<(string DestPath, string BackupPath)>();
        var addedFiles = new List<string>();

        try
        {
            if (string.IsNullOrWhiteSpace(sourceZipPath) || !File.Exists(sourceZipPath))
            {
                return new ProfileBackupSummary { Success = false, Message = "Archivio backup .zip non trovato." };
            }

            Directory.CreateDirectory(targetProfilesDirectory);
            string fullRoot = Path.GetFullPath(targetProfilesDirectory);
            if (!fullRoot.EndsWith(Path.DirectorySeparatorChar)) fullRoot += Path.DirectorySeparatorChar;

            const int maxEntries = 200;
            const long maxSingleEntryBytes = 2 * 1024 * 1024; // 2 MB max per JSON file
            const long maxTotalBytes = 10 * 1024 * 1024;      // 10 MB total anti-zip-bomb cap

            // Phase 1: Validate ALL entries (syntax + semantic schema + unique normalized destinations) BEFORE touching disk!
            var validatedFiles = new List<(string FileName, string DestPath, string Content)>();
            var seenDestPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long totalReadBytes = 0;

            using (var zip = ZipFile.OpenRead(sourceZipPath))
            {
                if (zip.Entries.Count > maxEntries)
                {
                    return new ProfileBackupSummary { Success = false, Message = $"Archivio backup respinto: troppi file ({zip.Entries.Count} > {maxEntries})." };
                }

                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrWhiteSpace(entry.Name)) continue;
                    if (!entry.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                    if (entry.Name.Equals("_backup_manifest.json", StringComparison.OrdinalIgnoreCase)) continue;
                    if (ExcludedPrefixes.Any(p => entry.Name.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;
                    if (SecurityHelper.IsReservedWindowsFilename(entry.Name)) continue;
                    if (entry.Length > maxSingleEntryBytes)
                    {
                        return new ProfileBackupSummary { Success = false, Message = $"File troppo grande nell'archivio backup ({entry.Name})." };
                    }

                    // Bounded stream read (defends against forged ZIP headers / zip-bombs)
                    using var stream = entry.Open();
                    using var ms = new MemoryStream();
                    byte[] buf = new byte[16384];
                    int bytesRead;
                    long entryRead = 0;
                    while ((bytesRead = stream.Read(buf, 0, buf.Length)) > 0)
                    {
                        entryRead += bytesRead;
                        totalReadBytes += bytesRead;
                        if (entryRead > maxSingleEntryBytes || totalReadBytes > maxTotalBytes)
                        {
                            return new ProfileBackupSummary { Success = false, Message = "Archivio backup respinto per sicurezza (limite dimensione superato)." };
                        }
                        ms.Write(buf, 0, bytesRead);
                    }

                    string content = System.Text.Encoding.UTF8.GetString(ms.ToArray());
                    using (var doc = JsonDocument.Parse(content))
                    {
                        if (!ValidateSemanticSchema(entry.Name, doc.RootElement, out string schemaErr))
                        {
                            return new ProfileBackupSummary { Success = false, Message = $"Ripristino annullato (nessun file modificato): {schemaErr}" };
                        }
                    }

                    string destPath = Path.GetFullPath(Path.Combine(targetProfilesDirectory, entry.Name));
                    if (!destPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException($"Percorso non sicuro nell'archivio backup: {entry.FullName}");
                    }

                    // Reject duplicate normalized destinations inside the archive (P2-08)
                    if (!seenDestPaths.Add(destPath))
                    {
                        return new ProfileBackupSummary { Success = false, Message = $"Archivio backup respinto: destinazione duplicata '{entry.Name}'." };
                    }

                    if (!overwriteTelemetryPreferences && entry.Name.Equals("_settings.json", StringComparison.OrdinalIgnoreCase))
                    {
                        content = PreserveLocalSharingPreferences(content, destPath);
                    }

                    validatedFiles.Add((entry.Name, destPath, content));
                }
            }

            if (validatedFiles.Count == 0)
            {
                return new ProfileBackupSummary { Success = false, Message = "Nessun file .json valido trovato nell'archivio selezionato." };
            }

            // Phase 2: Stage ALL validated files into an isolated staging dir & snapshot originals into rollback dir
            Directory.CreateDirectory(stageDir);
            Directory.CreateDirectory(rollbackDir);

            var stagedPairs = new List<(string StagePath, string DestPath, string FileName)>();
            foreach (var (fileName, destPath, content) in validatedFiles)
            {
                string stPath = Path.Combine(stageDir, fileName);
                File.WriteAllText(stPath, content);
                stagedPairs.Add((stPath, destPath, fileName));
            }

            // Phase 3: Transactional swap with full rollback on ANY failure (including failure on 2nd+ file!)
            foreach (var (stPath, destPath, fileName) in stagedPairs)
            {
                beforeCommitSingleFileHook?.Invoke(fileName);

                if (File.Exists(destPath))
                {
                    string bakPath = Path.Combine(rollbackDir, fileName);
                    File.Copy(destPath, bakPath, overwrite: true);
                    replacedFiles.Add((destPath, bakPath));
                }
                else
                {
                    addedFiles.Add(destPath);
                }

                File.Move(stPath, destPath, overwrite: true);
            }

            // Commit succeeded -> clean up staging & rollback directories
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true); } catch { }
            try { if (Directory.Exists(rollbackDir)) Directory.Delete(rollbackDir, true); } catch { }

            return new ProfileBackupSummary
            {
                Success = true,
                FileCount = validatedFiles.Count,
                ArchivePath = sourceZipPath,
                Message = $"✓ Ripristinati {validatedFiles.Count} file di configurazione/profili! I profili CPU, Profiles Table e impostazioni sono pronti."
            };
        }
        catch (Exception ex)
        {
            // Global transactional rollback: restore EVERY previously replaced file and remove EVERY newly added file!
            int rollbackErrors = 0;
            foreach (var added in addedFiles)
            {
                try { if (File.Exists(added)) File.Delete(added); } catch { rollbackErrors++; }
            }
            for (int i = replacedFiles.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (File.Exists(replacedFiles[i].BackupPath))
                        File.Copy(replacedFiles[i].BackupPath, replacedFiles[i].DestPath, overwrite: true);
                }
                catch
                {
                    rollbackErrors++;
                }
            }
            try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true); } catch { }
            if (rollbackErrors == 0)
            {
                try { if (Directory.Exists(rollbackDir)) Directory.Delete(rollbackDir, true); } catch { }
            }

            string rbNote = rollbackErrors == 0
                ? "rollback completo eseguito (stato originale integro)"
                : $"ATTENZIONE: rollback incompleto ({rollbackErrors} errori), copia di sicurezza conservata in {rollbackDir}";
            return new ProfileBackupSummary { Success = false, Message = $"Errore durante il ripristino backup ({rbNote}): {ex.Message}" };
        }
    }
}
