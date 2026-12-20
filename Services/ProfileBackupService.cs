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
        "session_blackbox",
        "tuning_checkpoint"
    };

    public static ProfileBackupSummary ExportBackupZip(string profilesDirectory, string destinationZipPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(profilesDirectory) || !Directory.Exists(profilesDirectory))
            {
                return new ProfileBackupSummary { Success = false, Message = "Cartella profili non trovata." };
            }

            string? destDir = Path.GetDirectoryName(destinationZipPath);
            if (!string.IsNullOrEmpty(destDir)) Directory.CreateDirectory(destDir);
            if (File.Exists(destinationZipPath)) File.Delete(destinationZipPath);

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

            using (var zip = ZipFile.Open(destinationZipPath, ZipArchiveMode.Create))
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
            return new ProfileBackupSummary { Success = false, Message = $"Errore durante il backup: {ex.Message}" };
        }
    }

    public static ProfileBackupSummary ImportBackupZip(string sourceZipPath, string targetProfilesDirectory)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sourceZipPath) || !File.Exists(sourceZipPath))
            {
                return new ProfileBackupSummary { Success = false, Message = "Archivio backup .zip non trovato." };
            }

            Directory.CreateDirectory(targetProfilesDirectory);
            string fullRoot = Path.GetFullPath(targetProfilesDirectory);
            if (!fullRoot.EndsWith(Path.DirectorySeparatorChar)) fullRoot += Path.DirectorySeparatorChar;

            int restored = 0;
            using (var zip = ZipFile.OpenRead(sourceZipPath))
            {
                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrWhiteSpace(entry.Name)) continue;
                    if (!entry.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                    if (entry.Name.Equals("_backup_manifest.json", StringComparison.OrdinalIgnoreCase)) continue;
                    if (ExcludedPrefixes.Any(p => entry.Name.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue;

                    // Validate JSON syntax before overwriting existing user files
                    using (var sr = new StreamReader(entry.Open()))
                    {
                        string content = sr.ReadToEnd();
                        using var _ = JsonDocument.Parse(content);

                        string destPath = Path.GetFullPath(Path.Combine(targetProfilesDirectory, entry.Name));
                        if (!destPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException($"Percorso non sicuro nell'archivio backup: {entry.FullName}");
                        }

                        File.WriteAllText(destPath, content);
                        restored++;
                    }
                }
            }

            if (restored == 0)
            {
                return new ProfileBackupSummary { Success = false, Message = "Nessun file .json valido trovato nell'archivio selezionato." };
            }

            return new ProfileBackupSummary
            {
                Success = true,
                FileCount = restored,
                ArchivePath = sourceZipPath,
                Message = $"✓ Ripristinati {restored} file di configurazione/profili! I profili CPU, Profiles Table e impostazioni sono pronti."
            };
        }
        catch (Exception ex)
        {
            return new ProfileBackupSummary { Success = false, Message = $"Errore durante il ripristino backup: {ex.Message}" };
        }
    }
}
