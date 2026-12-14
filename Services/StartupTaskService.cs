using System.Diagnostics;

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

        string command = $"\\\"{exePath}\\\" --startup";
        var (exitCode, output) = RunSchtasks($"/Create /TN \"{TaskName}\" /TR \"{command}\" /SC ONLOGON /RL HIGHEST /F");
        if (exitCode == 0)
        {
            return (true, "Avvio automatico con Windows attivato! Al prossimo accesso il profilo verrà applicato automaticamente.");
        }

        string detail = string.IsNullOrWhiteSpace(output)
            ? $"Codice uscita {exitCode} (avvia RyzenTuner come Amministratore)."
            : output.Trim();
        return (false, $"Impossibile registrare l'avvio automatico: {detail}");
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
            FileName = "schtasks.exe",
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
