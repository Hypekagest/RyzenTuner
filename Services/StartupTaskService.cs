using System.Diagnostics;
using System.IO;

namespace RyzenTuner.Services;

/// <summary>
/// Manages an elevated Windows Task Scheduler logon entry ("RyzenTuner_AutoApply")
/// via schtasks.exe so RyzenTuner can re-apply saved SMU settings at logon without UAC prompts.
/// </summary>
public sealed class StartupTaskService
{
    public const string TaskName = "RyzenTuner_AutoApply";

    public bool IsTaskRegistered()
    {
        try
        {
            var (exitCode, _) = RunSchtasks($"/Query /TN \"{TaskName}\"");
            return exitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public (bool Success, string Message) EnableStartupTask(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return (false, "Percorso eseguibile RyzenTuner.exe non valido.");
        }

        string canonical;
        try { canonical = Path.GetFullPath(exePath.Trim()); }
        catch { return (false, "Percorso eseguibile non valido."); }

        if (!File.Exists(canonical) ||
            canonical.IndexOfAny(new[] { '"', '\r', '\n', '&', '|', ';', '`', '$' }) >= 0)
        {
            return (false, "Percorso eseguibile RyzenTuner.exe non sicuro o inesistente.");
        }

        string command = $"\\\"{canonical}\\\" --startup";
        var (exitCode, output) = RunSchtasks($"/Create /TN \"{TaskName}\" /TR \"{command}\" /SC ONLOGON /RL HIGHEST /F");
        if (exitCode == 0)
        {
            string aclNote = SecurityHelper.IsInProtectedProgramFiles(canonical)
                ? string.Empty
                : " (Consiglio sicurezza: installa RyzenTuner in Programmi tramite il Setup per massima protezione ACL.)";
            return (true, $"Avvio automatico con Windows attivato! Al prossimo accesso il profilo verrà applicato automaticamente.{aclNote}");
        }

        string detail = string.IsNullOrWhiteSpace(output)
            ? $"Codice uscita {exitCode} (avvia RyzenTuner come Amministratore)."
            : output.Trim();
        return (false, $"Impossibile registrare l'avvio automatico: {detail}");
    }

    /// <summary>
    /// Checks if an existing RyzenTuner_AutoApply scheduled task still points to an outdated executable path
    /// (e.g. an old Release_v5.1.10 folder) and automatically updates it to the currently running executable.
    /// </summary>
    public bool RefreshTaskPathIfStale(string currentExePath)
    {
        if (string.IsNullOrWhiteSpace(currentExePath) || !File.Exists(currentExePath)) return false;
        try
        {
            string canonical = Path.GetFullPath(currentExePath.Trim());
            var (exitCode, output) = RunSchtasks($"/Query /TN \"{TaskName}\" /FO LIST /V");
            if (exitCode != 0 || string.IsNullOrWhiteSpace(output)) return false;

            if (output.Contains(canonical, StringComparison.OrdinalIgnoreCase))
            {
                return false; // Already pointing to current executable
            }

            var res = EnableStartupTask(canonical);
            return res.Success;
        }
        catch
        {
            return false;
        }
    }

    public (bool Success, string Message) DisableStartupTask()
    {
        var (exitCode, output) = RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
        if (exitCode == 0 || !IsTaskRegistered())
        {
            return (true, "Avvio automatico con Windows disattivato.");
        }

        return (false, $"Impossibile rimuovere il task di avvio: {output.Trim()}");
    }

    private static (int ExitCode, string Output) RunSchtasks(string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = SecurityHelper.SchtasksExePath,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi);
        if (proc == null)
        {
            return (-1, "Impossibile avviare schtasks.exe");
        }

        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(5000);
        return (proc.ExitCode, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
    }
}
