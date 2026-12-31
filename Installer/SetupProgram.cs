using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("RyzenTuner Setup Installer")]
[assembly: AssemblyDescription("Programma di installazione ufficiale di RyzenTuner by Hypekagest")]
[assembly: AssemblyCompany("Hypekagest")]
[assembly: AssemblyProduct("RyzenTuner by Hypekagest")]
[assembly: AssemblyCopyright("Copyright (c) 2026 Hypekagest. Tutti i diritti riservati.")]
[assembly: AssemblyVersion("5.1.46.0")]
[assembly: AssemblyFileVersion("5.1.46.0")]
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace RyzenTunerSetup
{
    internal static class Program
    {
        public const string AppVersion = "5.1.46";
        public const string BuildChannel = "STABLE";
        public static bool IsTestChannel { get { return string.Equals(BuildChannel, "TEST", StringComparison.OrdinalIgnoreCase); } }
        public const string AppDisplayName = "RyzenTuner";
        public const string Publisher = "Hypekagest";
        public const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\RyzenTuner_Hypekagest";
        public const string PayloadResourceName = "RyzenTuner.Payload.zip";
        public const string IconPngResourceName = "RyzenTuner.app_icon.png";

        [STAThread]
        private static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool uninstallMode = false;
            bool silentMode = false;
            bool skipShortcuts = false;
            bool acceptTestTelemetry = false;
            string customDir = null;

            // Auto-detect Uninstall.exe when double-clicked directly (even without --uninstall argument!)
            string ownExeName = Path.GetFileName(Assembly.GetExecutingAssembly().Location ?? string.Empty);
            if (!string.IsNullOrEmpty(ownExeName) && ownExeName.IndexOf("uninstall", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                uninstallMode = true;
            }

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i] ?? string.Empty;
                if (a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase) || a.Equals("/uninstall", StringComparison.OrdinalIgnoreCase))
                    uninstallMode = true;
                else if (a.Equals("--silent", StringComparison.OrdinalIgnoreCase) || a.Equals("/S", StringComparison.OrdinalIgnoreCase))
                    silentMode = true;
                else if (a.Equals("--no-shortcuts", StringComparison.OrdinalIgnoreCase))
                    skipShortcuts = true;
                else if (a.Equals("--accept-test-telemetry", StringComparison.OrdinalIgnoreCase))
                    acceptTestTelemetry = true;
                else if (a.Equals("--dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    customDir = args[++i];
            }

            if (uninstallMode)
            {
                return RunUninstaller(silentMode, customDir);
            }

            if (silentMode)
            {
                if (IsTestChannel && !acceptTestTelemetry)
                {
                    Console.Error.WriteLine("Installazione silente TEST bloccata: specifica --accept-test-telemetry per confermare il consenso obbligatorio alla telemetria diagnostica anonima.");
                    return 2;
                }
                string target = string.IsNullOrEmpty(customDir) ? GetDefaultInstallDir() : customDir;
                string err;
                bool ok = InstallCore(target, !skipShortcuts, !skipShortcuts, !skipShortcuts, null, out err);
                return ok ? 0 : 1;
            }

            Application.Run(new SetupWizardForm(customDir));
            return 0;
        }

        public static string GetDefaultInstallDir()
        {
            // Install into Admin-protected %ProgramFiles%\RyzenTuner so elevated binaries & Startup Task
            // cannot be tampered with by medium-integrity processes!
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrEmpty(pf))
            {
                return Path.Combine(pf, "RyzenTuner");
            }
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs",
                "RyzenTuner");
        }

        public static bool IsDotNet10DesktopInstalled()
        {
            try
            {
                string[] roots = new[]
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"dotnet\shared\Microsoft.WindowsDesktop.App"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"dotnet\shared\Microsoft.WindowsDesktop.App")
                };
                foreach (string root in roots)
                {
                    if (!Directory.Exists(root)) continue;
                    string[] dirs = Directory.GetDirectories(root, "10.*");
                    if (dirs != null && dirs.Length > 0) return true;
                }
            }
            catch { }
            return false;
        }

        public static bool IsPawnIoInstalled()
        {
            try
            {
                string sysDrv = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\PawnIO.sys");
                if (File.Exists(sysDrv)) return true;
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO"))
                {
                    if (k != null) return true;
                }
            }
            catch { }
            return false;
        }

        private static bool ProcessBelongsToTargetDir(Process p, string normRoot)
        {
            // P0-09 FAIL-CLOSED: NEVER kill a process whose executable path cannot be positively verified
            // to reside inside the target installation directory!
            if (string.IsNullOrEmpty(normRoot)) return false;
            try
            {
                string exe = p.MainModule != null ? p.MainModule.FileName : null;
                if (string.IsNullOrEmpty(exe)) return false;
                return Path.GetFullPath(exe).StartsWith(normRoot, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static bool StopRunningRyzenTuner(out bool stillRunning, string targetInstallDir = null)
        {
            stillRunning = false;
            string normRoot = null;
            if (!string.IsNullOrWhiteSpace(targetInstallDir))
            {
                try
                {
                    normRoot = Path.GetFullPath(targetInstallDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                }
                catch { }
            }

            try
            {
                Process[] procs = Process.GetProcessesByName("RyzenTuner");
                foreach (Process p in procs)
                {
                    try
                    {
                        if (!ProcessBelongsToTargetDir(p, normRoot)) continue;
                        p.CloseMainWindow();
                        if (!p.WaitForExit(2500)) p.Kill();
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
                Process[] hosts = Process.GetProcessesByName("RyzenTuner.SmuHost");
                foreach (Process p in hosts)
                {
                    try
                    {
                        if (!ProcessBelongsToTargetDir(p, normRoot)) continue;
                        p.Kill();
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
                Thread.Sleep(350);

                Process[] remain = Process.GetProcessesByName("RyzenTuner");
                foreach (Process p in remain)
                {
                    if (ProcessBelongsToTargetDir(p, normRoot)) stillRunning = true;
                    p.Dispose();
                }
            }
            catch { }
            return !stillRunning;
        }

        public static bool InstallCore(
            string installDir,
            bool createDesktopShortcut,
            bool createStartMenuShortcuts,
            bool registerInWindows,
            Action<int, string> onProgress,
            out string errorMessage)
        {
            errorMessage = string.Empty;
            try
            {
                if (onProgress != null) onProgress(5, "Chiusura eventuali istanze di RyzenTuner in esecuzione...");
                bool stillRunning;
                if (!StopRunningRyzenTuner(out stillRunning, installDir) && stillRunning)
                {
                    errorMessage = "RyzenTuner è attualmente in esecuzione come Amministratore. Chiudilo prima di avviare l'installazione.";
                    return false;
                }

                Directory.CreateDirectory(installDir);
                string fullInstallRoot = Path.GetFullPath(installDir);
                if (!fullInstallRoot.EndsWith(Path.DirectorySeparatorChar.ToString()))
                    fullInstallRoot += Path.DirectorySeparatorChar;

                var installedManifest = new List<string>();
                if (onProgress != null) onProgress(15, "Estrazione del pacchetto RyzenTuner v" + AppVersion + "...");
                Assembly asm = Assembly.GetExecutingAssembly();
                using (Stream resStream = asm.GetManifestResourceStream(PayloadResourceName))
                {
                    if (resStream == null)
                    {
                        errorMessage = "Risorsa interna payload non trovata nell'installer.";
                        return false;
                    }

                    using (ZipArchive archive = new ZipArchive(resStream, ZipArchiveMode.Read))
                    {
                        int total = Math.Max(1, archive.Entries.Count);
                        int done = 0;
                        foreach (ZipArchiveEntry entry in archive.Entries)
                        {
                            string rel = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                            string destPath = Path.GetFullPath(Path.Combine(installDir, rel));
                            // Guard against Zip-Slip path traversal
                            if (!destPath.StartsWith(fullInstallRoot, StringComparison.OrdinalIgnoreCase))
                            {
                                throw new InvalidOperationException("Percorso non valido nell'archivio: " + entry.FullName);
                            }
                            if (string.IsNullOrEmpty(entry.Name))
                            {
                                Directory.CreateDirectory(destPath);
                            }
                            else
                            {
                                string parent = Path.GetDirectoryName(destPath);
                                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                                entry.ExtractToFile(destPath, true);
                                installedManifest.Add(rel.TrimStart(Path.DirectorySeparatorChar));
                            }
                            done++;
                            int pct = 15 + (int)(done * 65.0 / total);
                            if (onProgress != null) onProgress(pct, "Installazione: " + entry.Name);
                        }
                    }
                }

                // Write or clean channel marker file so RyzenTuner knows whether it is running as TEST or STABLE
                string channelMarker = Path.Combine(installDir, "build_channel.txt");
                if (IsTestChannel)
                {
                    File.WriteAllText(channelMarker, "TEST" + Environment.NewLine);
                    installedManifest.Add("build_channel.txt");
                }
                else if (File.Exists(channelMarker))
                {
                    try { File.Delete(channelMarker); } catch { }
                }

                // Copy self as Uninstall.exe inside install folder
                if (onProgress != null) onProgress(84, "Configurazione programma di disinstallazione...");
                string selfPath = asm.Location;
                string uninstallExe = Path.Combine(installDir, "Uninstall.exe");
                if (!string.IsNullOrEmpty(selfPath) && File.Exists(selfPath) &&
                    !string.Equals(Path.GetFullPath(selfPath), Path.GetFullPath(uninstallExe), StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(selfPath, uninstallExe, true);
                }
                installedManifest.Add("Uninstall.exe");

                // P0-09: Persist exact manifest of installed files so Uninstall NEVER deletes unrelated user files!
                string manifestPath = Path.Combine(installDir, "_install_manifest.txt");
                File.WriteAllLines(manifestPath, installedManifest.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), Encoding.UTF8);

                string mainExe = Path.Combine(installDir, "RyzenTuner.exe");

                if (createDesktopShortcut && File.Exists(mainExe))
                {
                    string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    if (!string.IsNullOrWhiteSpace(desktopDir) && Path.IsPathRooted(desktopDir))
                    {
                        if (onProgress != null) onProgress(90, "Creazione collegamento sul Desktop...");
                        string desktopLnk = Path.Combine(desktopDir, "RyzenTuner.lnk");
                        CreateShortcut(desktopLnk, mainExe, string.Empty, installDir, "RyzenTuner v" + AppVersion + " by Hypekagest");
                    }
                }

                if (createStartMenuShortcuts && File.Exists(mainExe))
                {
                    string programsDir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
                    if (!string.IsNullOrWhiteSpace(programsDir) && Path.IsPathRooted(programsDir))
                    {
                        if (onProgress != null) onProgress(94, "Creazione collegamenti nel Menu Start...");
                        string startDir = Path.Combine(programsDir, "RyzenTuner");
                        Directory.CreateDirectory(startDir);
                        CreateShortcut(Path.Combine(startDir, "RyzenTuner.lnk"), mainExe, string.Empty, installDir, "RyzenTuner v" + AppVersion + " by Hypekagest");
                        installedManifest.Add("STARTMENU:RyzenTuner.lnk");
                        if (File.Exists(uninstallExe))
                        {
                            CreateShortcut(Path.Combine(startDir, "Disinstalla RyzenTuner.lnk"), uninstallExe, "--uninstall", installDir, "Disinstalla RyzenTuner");
                            installedManifest.Add("STARTMENU:Disinstalla RyzenTuner.lnk");
                        }
                    }
                }

                // Re-write manifest AFTER Start Menu shortcuts so all tracked shortcuts are recorded (P0-09)
                File.WriteAllLines(manifestPath, installedManifest.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), Encoding.UTF8);

                if (registerInWindows)
                {
                    if (onProgress != null) onProgress(98, "Registrazione in App installate di Windows...");
                    RegisterUninstallEntry(installDir, mainExe, uninstallExe);
                }

                if (onProgress != null) onProgress(100, "Installazione completata con successo!");
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
        }

        private static void RegisterUninstallEntry(string installDir, string mainExe, string uninstallExe)
        {
            try
            {
                long sizeBytes = 0;
                foreach (string f in Directory.GetFiles(installDir, "*", SearchOption.AllDirectories))
                {
                    try { sizeBytes += new FileInfo(f).Length; } catch { }
                }
                int sizeKb = (int)Math.Max(1024, sizeBytes / 1024);

                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(UninstallKeyPath))
                {
                    if (key == null) return;
                    key.SetValue("DisplayName", "RyzenTuner by Hypekagest");
                    key.SetValue("DisplayVersion", AppVersion);
                    key.SetValue("Publisher", Publisher);
                    key.SetValue("InstallLocation", installDir);
                    key.SetValue("DisplayIcon", mainExe);
                    key.SetValue("UninstallString", "\"" + uninstallExe + "\" --uninstall");
                    key.SetValue("QuietUninstallString", "\"" + uninstallExe + "\" --uninstall --silent");
                    key.SetValue("URLInfoAbout", "https://github.com/Hypekagest/RyzenTuner");
                    key.SetValue("EstimatedSize", sizeKb, RegistryValueKind.DWord);
                    key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                    key.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
                }
            }
            catch { }
        }

        public static void CreateShortcut(string shortcutPath, string targetPath, string arguments, string workingDir, string description)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return;
                object shell = Activator.CreateInstance(shellType);
                object lnk = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { shortcutPath });
                Type lnkType = lnk.GetType();
                lnkType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { targetPath });
                lnkType.InvokeMember("Arguments", BindingFlags.SetProperty, null, lnk, new object[] { arguments ?? string.Empty });
                lnkType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { workingDir });
                lnkType.InvokeMember("Description", BindingFlags.SetProperty, null, lnk, new object[] { description });
                lnkType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { targetPath + ",0" });
                lnkType.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
                Marshal.FinalReleaseComObject(lnk);
                Marshal.FinalReleaseComObject(shell);
            }
            catch { }
        }

        public static bool IsRunningAsAdministrator()
        {
            try
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                {
                    WindowsPrincipal principal = new WindowsPrincipal(id);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch { return false; }
        }

        private static bool RequiresAdminForPath(string dirPath)
        {
            if (string.IsNullOrEmpty(dirPath)) return false;
            try
            {
                string full = Path.GetFullPath(dirPath);
                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                return (!string.IsNullOrEmpty(pf) && full.StartsWith(pf.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) ||
                       (!string.IsNullOrEmpty(pf86) && full.StartsWith(pf86.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
            }
            catch { return false; }
        }

        private static bool TryRelaunchElevated(string arguments)
        {
            try
            {
                string selfExe = Assembly.GetExecutingAssembly().Location;
                if (string.IsNullOrEmpty(selfExe) || !File.Exists(selfExe)) return false;
                Process.Start(new ProcessStartInfo
                {
                    FileName = selfExe,
                    Arguments = arguments,
                    UseShellExecute = true,
                    Verb = "runas"
                });
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static int RunUninstaller(bool silent, string overrideDir)
        {
            string selfExe = Path.GetFullPath(Assembly.GetExecutingAssembly().Location ?? string.Empty);
            string ownDir = Path.GetDirectoryName(selfExe) ?? string.Empty;
            string installDir = !string.IsNullOrEmpty(overrideDir)
                ? overrideDir
                : ((!string.IsNullOrEmpty(ownDir) && File.Exists(Path.Combine(ownDir, "RyzenTuner.exe")))
                    ? ownDir
                    : GetDefaultInstallDir());

            installDir = Path.GetFullPath(installDir);

            // Safety guard: never allow deleting an arbitrary folder that doesn't look like RyzenTuner
            if (installDir.IndexOf("RyzenTuner", StringComparison.OrdinalIgnoreCase) < 0)
            {
                if (!silent)
                {
                    MessageBox.Show("Cartella di disinstallazione non valida: " + installDir, "Disinstalla RyzenTuner", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                return 2;
            }

            // If uninstalling from %ProgramFiles% without Administrator privileges, auto-elevate via UAC!
            if (!silent && RequiresAdminForPath(installDir) && !IsRunningAsAdministrator())
            {
                if (TryRelaunchElevated("--uninstall --dir \"" + installDir + "\""))
                {
                    return 0;
                }
                MessageBox.Show(
                    "Permessi di Amministratore richiesti per rimuovere RyzenTuner da:\n" + installDir,
                    "Disinstalla RyzenTuner — Privilegi Richiesti",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return 1;
            }

            if (!silent)
            {
                DialogResult res = MessageBox.Show(
                    "Vuoi disinstallare completamente RyzenTuner v" + AppVersion + " da:\n" + installDir + "\n\nVerranno rimossi i file dell'applicazione, i collegamenti e l'avvio automatico.\n(I tuoi profili CO/OC salvati in %LOCALAPPDATA%\\RyzenTuner\\Profiles rimarranno al sicuro!)",
                    "Disinstalla RyzenTuner — Hypekagest",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (res != DialogResult.Yes) return 0;
            }

            bool stillRunning;
            if (!StopRunningRyzenTuner(out stillRunning, installDir) && stillRunning)
            {
                if (!silent)
                {
                    MessageBox.Show("Impossibile chiudere RyzenTuner in esecuzione. Chiudilo manualmente e riprova la disinstallazione.", "Disinstalla RyzenTuner", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                return 3;
            }

            // Remove Windows Startup Scheduled Task using absolute System32 path
            try
            {
                using (Process sp = Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
                    Arguments = "/Delete /TN \"RyzenTuner_AutoApply\" /F",
                    WindowStyle = ProcessWindowStyle.Hidden,
                    CreateNoWindow = true,
                    UseShellExecute = false
                }))
                {
                    if (sp != null) sp.WaitForExit(3000);
                }
            }
            catch { }

            // Remove shortcuts & registry entries (CRITICAL: verify SpecialFolder is non-empty & rooted before deleting!)
            try
            {
                string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (!string.IsNullOrWhiteSpace(desktopDir) && Path.IsPathRooted(desktopDir))
                {
                    string desktopLnk = Path.Combine(desktopDir, "RyzenTuner.lnk");
                    if (File.Exists(desktopLnk)) File.Delete(desktopLnk);
                }
            }
            catch { }
            string manifestFile = Path.Combine(installDir, "_install_manifest.txt");
            var trackedStartMenuLinks = new List<string>();
            if (File.Exists(manifestFile))
            {
                try
                {
                    foreach (string rawLine in File.ReadAllLines(manifestFile, Encoding.UTF8))
                    {
                        string trimmed = (rawLine ?? string.Empty).Trim();
                        if (trimmed.StartsWith("STARTMENU:", StringComparison.OrdinalIgnoreCase))
                        {
                            string linkName = Path.GetFileName(trimmed.Substring("STARTMENU:".Length).Trim());
                            if (!string.IsNullOrEmpty(linkName) && linkName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                                trackedStartMenuLinks.Add(linkName);
                        }
                    }
                }
                catch { }
            }
            if (trackedStartMenuLinks.Count == 0)
            {
                trackedStartMenuLinks.Add("RyzenTuner.lnk");
                trackedStartMenuLinks.Add("Disinstalla RyzenTuner.lnk");
            }

            try
            {
                string programsDir = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
                if (!string.IsNullOrWhiteSpace(programsDir) && Path.IsPathRooted(programsDir) &&
                    (programsDir.IndexOf("Start Menu", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     programsDir.IndexOf("Programs", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    string startDir = Path.Combine(programsDir, "RyzenTuner");
                    if (Directory.Exists(startDir) && ((File.GetAttributes(startDir) & FileAttributes.ReparsePoint) == 0))
                    {
                        // P0-09: Delete ONLY tracked Start Menu .lnk files and remove folder ONLY when empty (never recursive)!
                        foreach (string lnkName in trackedStartMenuLinks.Distinct(StringComparer.OrdinalIgnoreCase))
                        {
                            string lnkPath = Path.Combine(startDir, lnkName);
                            if (File.Exists(lnkPath))
                            {
                                try { File.Delete(lnkPath); } catch { }
                            }
                        }
                        if (Directory.GetFileSystemEntries(startDir).Length == 0)
                        {
                            Directory.Delete(startDir, false);
                        }
                    }
                }
            }
            catch { }
            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKeyPath, false); } catch { }
            try { Registry.LocalMachine.DeleteSubKeyTree(UninstallKeyPath, false); } catch { }

            // P0-09 SAFE MANIFEST-ONLY UNINSTALL:
            // Delete EXCLUSIVELY files recorded in _install_manifest.txt (or unmistakable RyzenTuner binaries on legacy installs),
            // preserve ALL unrelated user files/folders (including README.md/LICENSE on legacy installs), and remove subdirectories ONLY if empty!
            int failedDeletes = 0;
            string firstDeleteErr = string.Empty;
            bool isReparse = Directory.Exists(installDir) && ((File.GetAttributes(installDir) & FileAttributes.ReparsePoint) != 0);
            string fullRootWithSep = installDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

            if (Directory.Exists(installDir) && !isReparse)
            {
                var filesToDelete = new List<string>();
                if (File.Exists(manifestFile))
                {
                    foreach (string rawLine in File.ReadAllLines(manifestFile, Encoding.UTF8))
                    {
                        string rel = (rawLine ?? string.Empty).Trim();
                        if (string.IsNullOrEmpty(rel) || rel.StartsWith("STARTMENU:", StringComparison.OrdinalIgnoreCase)) continue;
                        rel = rel.Replace('/', Path.DirectorySeparatorChar);
                        string candidate = Path.GetFullPath(Path.Combine(installDir, rel));
                        if (candidate.StartsWith(fullRootWithSep, StringComparison.OrdinalIgnoreCase))
                        {
                            filesToDelete.Add(candidate);
                        }
                    }
                }
                else
                {
                    // Legacy fallback (pre-manifest install): delete ONLY unmistakable RyzenTuner-owned binaries/catalogs
                    // (NEVER generic filenames like README.md or LICENSE that could belong to user data!)
                    string[] knownRelPaths = new[]
                    {
                        "RyzenTuner.exe", "RyzenTuner.dll", "RyzenTuner.deps.json", "RyzenTuner.runtimeconfig.json",
                        "RyzenTuner.pdb", "RyzenTuner.SmuHost.exe", "RyzenTuner.SmuHost.exe.config", "build_channel.txt",
                        "GUIDA_COMPLETA.html", "GUIDA_COMPLETA.md",
                        @"Modules\PawnIO_setup.exe", @"Modules\ZenStates-Core.dll",
                        @"cloud\fleet_priors.json",
                        @"Config\hardware_catalog.json", @"Config\game_rules_catalog.json",
                        @"Config\dram_presets_catalog.json", @"Config\advisor_telemetry_catalog.json"
                    };
                    foreach (string rel in knownRelPaths)
                    {
                        filesToDelete.Add(Path.GetFullPath(Path.Combine(installDir, rel)));
                    }
                }

                var touchedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string fullFile in filesToDelete.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (string.Equals(fullFile, selfExe, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!File.Exists(fullFile)) continue;
                    try
                    {
                        File.SetAttributes(fullFile, FileAttributes.Normal);
                        File.Delete(fullFile);
                        string parentDir = Path.GetDirectoryName(fullFile);
                        while (!string.IsNullOrEmpty(parentDir) &&
                               parentDir.Length > installDir.Length &&
                               parentDir.StartsWith(fullRootWithSep, StringComparison.OrdinalIgnoreCase))
                        {
                            touchedDirs.Add(parentDir);
                            parentDir = Path.GetDirectoryName(parentDir);
                        }
                    }
                    catch (Exception ex)
                    {
                        failedDeletes++;
                        if (string.IsNullOrEmpty(firstDeleteErr)) firstDeleteErr = ex.Message;
                    }
                }

                // Delete manifest file itself after removing tracked payload
                if (failedDeletes == 0 && File.Exists(manifestFile))
                {
                    try { File.SetAttributes(manifestFile, FileAttributes.Normal); File.Delete(manifestFile); } catch { }
                }

                // Remove ONLY empty subdirectories bottom-up (NEVER recursively delete folders containing user files!)
                foreach (string dir in touchedDirs.OrderByDescending(d => d.Length))
                {
                    try
                    {
                        if (Directory.Exists(dir) &&
                            ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0) &&
                            Directory.GetFileSystemEntries(dir).Length == 0)
                        {
                            Directory.Delete(dir, false);
                        }
                    }
                    catch { }
                }
            }

            if (failedDeletes > 0)
            {
                if (!silent)
                {
                    MessageBox.Show(
                        "Disinstallazione parziale (" + failedDeletes + " file bloccati o senza permessi):\n" + firstDeleteErr + "\n\nChiudi RyzenTuner ed esegui Uninstall.exe come Amministratore.",
                        "Disinstalla RyzenTuner — Attenzione",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
                return 4;
            }

            // Show confirmation MessageBox BEFORE launching final self-delete of Uninstall.exe + empty folder ONLY!
            if (!silent)
            {
                MessageBox.Show("RyzenTuner è stato disinstallato correttamente da:\n" + installDir, "Disinstallazione Completata", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }

            // Clean up ONLY Uninstall.exe (and remove installDir ONLY if completely empty — NEVER -Recurse!)
            try
            {
                if (Directory.Exists(installDir) && !isReparse)
                {
                    string escapedDir = installDir.Replace("'", "''");
                    string escapedSelf = selfExe.Replace("'", "''");
                    int myPid = Process.GetCurrentProcess().Id;
                    string ps =
                        "$d=(Get-Date).AddSeconds(15); while((Get-Date)-lt $d){ if(-not(Get-Process -Id " + myPid + " -EA SilentlyContinue)){break}; Start-Sleep -Milliseconds 200 }; " +
                        "Start-Sleep -Milliseconds 250; " +
                        "if(Test-Path -LiteralPath '" + escapedSelf + "'){ Remove-Item -LiteralPath '" + escapedSelf + "' -Force -EA SilentlyContinue }; " +
                        "if((Test-Path -LiteralPath '" + escapedDir + "') -and (@(Get-ChildItem -LiteralPath '" + escapedDir + "' -Force -EA SilentlyContinue).Count -eq 0)){ [System.IO.Directory]::Delete('" + escapedDir + "', $false) }";
                    string encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(ps));
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                        Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand " + encoded,
                        WindowStyle = ProcessWindowStyle.Hidden,
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                }
            }
            catch { }

            return 0;
        }
    }

    internal sealed class SetupWizardForm : Form
    {
        private readonly Color _bgDark = Color.FromArgb(18, 20, 26);
        private readonly Color _bgCard = Color.FromArgb(26, 30, 39);
        private readonly Color _borderCol = Color.FromArgb(46, 51, 64);
        private readonly Color _accentOrange = Color.FromArgb(255, 123, 41);
        private readonly Color _accentCyan = Color.FromArgb(86, 194, 214);
        private readonly Color _accentGreen = Color.FromArgb(67, 196, 129);
        private readonly Color _textPrimary = Color.FromArgb(234, 238, 245);
        private readonly Color _textMuted = Color.FromArgb(152, 162, 179);

        private TextBox _txtInstallDir;
        private CheckBox _chkDesktop;
        private CheckBox _chkStartMenu;
        private CheckBox _chkPawnIo;
        private CheckBox _chkLaunchAfter;
        private CheckBox _chkAcceptLicense;
        private CheckBox _chkAcceptTestTelemetry;
        private Button _btnInstall;
        private Button _btnCancel;
        private Button _btnBrowse;
        private Button _btnDownloadDotNet;
        private ProgressBar _progressBar;
        private Label _lblStatus;
        private bool _installing;
        private bool _finished;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        public SetupWizardForm(string customDir)
        {
            Text = Program.IsTestChannel
                ? ("Installazione RyzenTuner TEST v" + Program.AppVersion + " (Build Diagnostica) — by Hypekagest")
                : ("Installazione RyzenTuner v" + Program.AppVersion + " — by Hypekagest");
            ClientSize = new Size(640, Program.IsTestChannel ? 664 : 528);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = _bgDark;
            ForeColor = _textPrimary;
            Font = new Font("Segoe UI", 9.5f);

            try { Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location); } catch { }

            HandleCreated += delegate
            {
                try
                {
                    int useDark = 1;
                    DwmSetWindowAttribute(Handle, 20, ref useDark, sizeof(int));
                }
                catch { }
            };

            BuildUi(string.IsNullOrEmpty(customDir) ? Program.GetDefaultInstallDir() : customDir);
        }

        private void BuildUi(string initialDir)
        {
            // Header Banner (explicit fixed-width labels so long TEST subtitle never clips at 100%/125%/150% DPI!)
            Panel header = new Panel { Dock = DockStyle.Top, Height = 92, BackColor = Color.FromArgb(22, 25, 33), Padding = new Padding(20, 14, 20, 12) };
            PictureBox pic = new PictureBox { Size = new Size(52, 52), Location = new Point(20, 20), SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Transparent };
            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(Program.IconPngResourceName))
                {
                    if (s != null) pic.Image = Image.FromStream(s);
                }
            }
            catch { }
            header.Controls.Add(pic);

            Label lblTitle = new Label
            {
                Text = Program.IsTestChannel
                    ? ("RYZENTUNER TEST v" + Program.AppVersion + " — BUILD DIAGNOSTICA")
                    : ("RYZENTUNER v" + Program.AppVersion + " — INSTALLAZIONE GUIDATA"),
                Font = new Font("Segoe UI", 13f, FontStyle.Bold),
                ForeColor = Program.IsTestChannel ? Color.FromArgb(245, 201, 123) : _accentOrange,
                Location = new Point(84, 14),
                Size = new Size(536, 26),
                AutoSize = false,
                AutoEllipsis = true
            };
            Label lblSub = new Label
            {
                Text = Program.IsTestChannel
                    ? "Versione TEST (beta) • Telemetria diagnostica anonima obbligatoria • by Hypekagest © 2026"
                    : "AMD Ryzen CPU, DRAM & GPU Tuning Suite (Zero-WinRing0) • by Hypekagest © 2026",
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = _accentCyan,
                Location = new Point(85, 43),
                Size = new Size(535, 36),
                AutoSize = false
            };
            header.Controls.Add(lblTitle);
            header.Controls.Add(lblSub);
            Controls.Add(header);

            int y = 106;

            // .NET 10 Runtime Check Banner (only highlighted if missing)
            bool hasNet10 = Program.IsDotNet10DesktopInstalled();
            Panel netCard = new Panel
            {
                Location = new Point(22, y),
                Size = new Size(596, hasNet10 ? 34 : 52),
                BackColor = hasNet10 ? Color.FromArgb(22, 38, 30) : Color.FromArgb(52, 34, 20),
                Padding = new Padding(10, 7, 10, 7)
            };
            Label lblNet = new Label
            {
                Text = hasNet10
                    ? "✓ Runtime .NET 10 Desktop rilevato sul PC — pronto per l'installazione!"
                    : "⚠ Runtime .NET 10 Desktop (x64) non rilevato: installalo prima di avviare RyzenTuner.",
                ForeColor = hasNet10 ? _accentGreen : Color.FromArgb(255, 196, 86),
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
                Location = new Point(10, 8),
                AutoSize = true
            };
            netCard.Controls.Add(lblNet);
            if (!hasNet10)
            {
                _btnDownloadDotNet = new Button
                {
                    Text = "Scarica .NET 10 (Microsoft)",
                    Location = new Point(406, 12),
                    Size = new Size(178, 28),
                    FlatStyle = FlatStyle.Flat,
                    BackColor = _accentOrange,
                    ForeColor = Color.White,
                    Cursor = Cursors.Hand
                };
                _btnDownloadDotNet.FlatAppearance.BorderSize = 0;
                _btnDownloadDotNet.Click += delegate
                {
                    try { Process.Start("https://dotnet.microsoft.com/en-us/download/dotnet/10.0"); } catch { }
                };
                netCard.Controls.Add(_btnDownloadDotNet);
            }
            Controls.Add(netCard);
            y += netCard.Height + 12;

            // Install Directory Card
            Panel dirCard = CreateCard(22, y, 596, 76);
            dirCard.Controls.Add(new Label
            {
                Text = "CARTELLA DI INSTALLAZIONE (aggiornamenti automatici abilitati senza blocchi UAC)",
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
                ForeColor = _textMuted,
                Location = new Point(12, 10),
                AutoSize = true
            });
            _txtInstallDir = new TextBox
            {
                Text = initialDir,
                Location = new Point(12, 34),
                Size = new Size(478, 26),
                BackColor = Color.FromArgb(16, 19, 25),
                ForeColor = _textPrimary,
                BorderStyle = BorderStyle.FixedSingle
            };
            _btnBrowse = new Button
            {
                Text = "Sfoglia...",
                Location = new Point(498, 33),
                Size = new Size(84, 27),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(40, 45, 58),
                ForeColor = _textPrimary,
                Cursor = Cursors.Hand
            };
            _btnBrowse.FlatAppearance.BorderColor = _borderCol;
            _btnBrowse.Click += delegate
            {
                using (FolderBrowserDialog fbd = new FolderBrowserDialog())
                {
                    fbd.SelectedPath = _txtInstallDir.Text;
                    fbd.Description = "Seleziona la cartella in cui installare RyzenTuner";
                    if (fbd.ShowDialog(this) == DialogResult.OK)
                    {
                        string sel = fbd.SelectedPath;
                        if (!sel.EndsWith("RyzenTuner", StringComparison.OrdinalIgnoreCase))
                            sel = Path.Combine(sel, "RyzenTuner");
                        _txtInstallDir.Text = sel;
                    }
                }
            };
            dirCard.Controls.Add(_txtInstallDir);
            dirCard.Controls.Add(_btnBrowse);
            Controls.Add(dirCard);
            y += dirCard.Height + 12;

            // Options Card
            Panel optCard = CreateCard(22, y, 596, 134);
            optCard.Controls.Add(new Label
            {
                Text = "OPZIONI DI INSTALLAZIONE",
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
                ForeColor = _textMuted,
                Location = new Point(12, 10),
                AutoSize = true
            });
            _chkDesktop = new CheckBox { Text = "Crea collegamento rapido sul Desktop", Checked = true, Location = new Point(14, 32), AutoSize = true, ForeColor = _textPrimary };
            _chkStartMenu = new CheckBox { Text = "Crea cartella nel Menu Start + voce in 'App installate' di Windows", Checked = true, Location = new Point(14, 56), AutoSize = true, ForeColor = _textPrimary };
            bool pawnInstalled = Program.IsPawnIoInstalled();
            _chkPawnIo = new CheckBox
            {
                Text = pawnInstalled
                    ? "Driver PawnIO già rilevato su questo PC (spunta solo se vuoi reinstallarlo)"
                    : "Avvia installazione driver PawnIO Microsoft-signed (consigliato per Vdroop & SMU Live)",
                Checked = !pawnInstalled,
                Location = new Point(14, 80),
                AutoSize = true,
                ForeColor = pawnInstalled ? _textMuted : _accentCyan
            };
            _chkLaunchAfter = new CheckBox { Text = "Avvia RyzenTuner automaticamente al termine", Checked = true, Location = new Point(14, 104), AutoSize = true, ForeColor = _textPrimary };
            optCard.Controls.Add(_chkDesktop);
            optCard.Controls.Add(_chkStartMenu);
            optCard.Controls.Add(_chkPawnIo);
            optCard.Controls.Add(_chkLaunchAfter);
            Controls.Add(optCard);
            y += optCard.Height + 10;

            // Mandatory Transparent Telemetry Disclosure Card (TEST build ONLY!)
            if (Program.IsTestChannel)
            {
                Panel testCard = new Panel
                {
                    Location = new Point(22, y),
                    Size = new Size(596, 126),
                    BackColor = Color.FromArgb(40, 31, 18)
                };
                testCard.Paint += delegate(object sender, PaintEventArgs e)
                {
                    using (Pen pen = new Pen(Color.FromArgb(229, 169, 60), 1))
                    {
                        e.Graphics.DrawRectangle(pen, 0, 0, testCard.Width - 1, testCard.Height - 1);
                    }
                };
                testCard.Controls.Add(new Label
                {
                    Text = "TELEMETRIA DIAGNOSTICA OBBLIGATORIA — VERSIONE TEST",
                    Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
                    ForeColor = Color.FromArgb(245, 201, 123),
                    Location = new Point(12, 8),
                    AutoSize = true
                });
                testCard.Controls.Add(new Label
                {
                    Text = "Questa versione TEST invia automaticamente in background solo dati tecnici anonimizzati (crash app, errori SMU/ADLX/NVML, sensori, micro-freeze UI, eventi stabilità WHEA-18/19, TDR 4101 e Kernel-Power 41, modello CPU/GPU) per migliorare RyzenTuner senza interrompere il normale utilizzo. ZERO file personali, ZERO nomi utente, ZERO dati privati.",
                    Font = new Font("Segoe UI", 8.3f),
                    ForeColor = _textPrimary,
                    Location = new Point(12, 28),
                    Size = new Size(572, 54)
                });
                _chkAcceptTestTelemetry = new CheckBox
                {
                    Text = "Accetto obbligatoriamente la raccolta di telemetria diagnostica anonima per la versione TEST (per rifiutare, annulla e usa la versione Stable).",
                    Checked = false,
                    Location = new Point(12, 84),
                    Size = new Size(572, 36),
                    Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
                    ForeColor = Color.FromArgb(255, 214, 130)
                };
                _chkAcceptTestTelemetry.CheckedChanged += delegate { UpdateInstallButtonEnabled(); };
                testCard.Controls.Add(_chkAcceptTestTelemetry);
                Controls.Add(testCard);
                y += testCard.Height + 10;
            }

            // License Checkbox
            _chkAcceptLicense = new CheckBox
            {
                Text = "Accetto i termini d'uso: Copyright © 2026 Hypekagest. Vietata la distribuzione non autorizzata.",
                Checked = true,
                Location = new Point(24, y),
                AutoSize = true,
                ForeColor = _textMuted
            };
            _chkAcceptLicense.CheckedChanged += delegate { UpdateInstallButtonEnabled(); };
            Controls.Add(_chkAcceptLicense);
            y += 28;

            // Progress & Status
            _lblStatus = new Label
            {
                Text = "Pronto per installare RyzenTuner v" + Program.AppVersion + " (tutti i profili CO/OC esistenti vengono preservati).",
                Location = new Point(24, y),
                Size = new Size(592, 20),
                ForeColor = _textMuted
            };
            Controls.Add(_lblStatus);
            y += 24;

            _progressBar = new ProgressBar
            {
                Location = new Point(24, y),
                Size = new Size(592, 16),
                Minimum = 0,
                Maximum = 100,
                Value = 0
            };
            Controls.Add(_progressBar);
            y += 28;

            // Bottom Action Buttons
            _btnCancel = new Button
            {
                Text = "Annulla",
                Location = new Point(386, y),
                Size = new Size(106, 36),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(40, 45, 58),
                ForeColor = _textPrimary,
                Cursor = Cursors.Hand
            };
            _btnCancel.FlatAppearance.BorderColor = _borderCol;
            _btnCancel.Click += delegate { if (!_installing) Close(); };

            _btnInstall = new Button
            {
                Text = "Installa Ora",
                Location = new Point(502, y),
                Size = new Size(114, 36),
                FlatStyle = FlatStyle.Flat,
                BackColor = _accentOrange,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            _btnInstall.FlatAppearance.BorderSize = 0;
            _btnInstall.Click += OnInstallClick;

            Controls.Add(_btnCancel);
            Controls.Add(_btnInstall);
            UpdateInstallButtonEnabled();
        }

        private void UpdateInstallButtonEnabled()
        {
            if (_installing || _finished || _btnInstall == null) return;
            bool licenseOk = _chkAcceptLicense != null && _chkAcceptLicense.Checked;
            bool testTelemetryOk = !Program.IsTestChannel || (_chkAcceptTestTelemetry != null && _chkAcceptTestTelemetry.Checked);
            _btnInstall.Enabled = licenseOk && testTelemetryOk;
        }

        private Panel CreateCard(int x, int y, int w, int h)
        {
            Panel p = new Panel { Location = new Point(x, y), Size = new Size(w, h), BackColor = _bgCard };
            p.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (Pen pen = new Pen(_borderCol, 1))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
                }
            };
            return p;
        }

        private void OnInstallClick(object sender, EventArgs e)
        {
            if (_finished)
            {
                Close();
                return;
            }

            string targetDir = (_txtInstallDir.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(targetDir))
            {
                MessageBox.Show("Specifica una cartella di installazione valida.", "RyzenTuner Setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _installing = true;
            _btnInstall.Enabled = false;
            _btnBrowse.Enabled = false;
            _btnCancel.Enabled = false;
            _txtInstallDir.Enabled = false;

            bool desk = _chkDesktop.Checked;
            bool start = _chkStartMenu.Checked;
            bool pawn = _chkPawnIo.Checked;
            bool launch = _chkLaunchAfter.Checked;

            Thread worker = new Thread((ThreadStart)delegate
            {
                string err;
                bool ok = Program.InstallCore(
                    targetDir,
                    desk,
                    start,
                    true,
                    delegate(int pct, string msg)
                    {
                        BeginInvoke((Action)delegate
                        {
                            _progressBar.Value = Math.Max(0, Math.Min(100, pct));
                            _lblStatus.Text = msg;
                        });
                    },
                    out err);

                // Run PawnIO installer on the background worker thread so the Setup UI never freezes!
                if (ok && pawn)
                {
                    string pawnExe = Path.Combine(targetDir, @"Modules\PawnIO_setup.exe");
                    if (File.Exists(pawnExe))
                    {
                        BeginInvoke((Action)delegate { _lblStatus.Text = "Avvio installazione PawnIO..."; });
                        try
                        {
                            using (Process p = Process.Start(new ProcessStartInfo { FileName = pawnExe, UseShellExecute = true }))
                            {
                                if (p != null) p.WaitForExit();
                            }
                        }
                        catch { }
                    }
                }

                BeginInvoke((Action)delegate
                {
                    _installing = false;
                    if (!ok)
                    {
                        _lblStatus.ForeColor = Color.FromArgb(224, 93, 102);
                        _lblStatus.Text = "Errore installazione: " + err;
                        _btnInstall.Enabled = true;
                        _btnBrowse.Enabled = true;
                        _btnCancel.Enabled = true;
                        _txtInstallDir.Enabled = true;
                        MessageBox.Show("Installazione non riuscita:\n" + err, "Errore RyzenTuner Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                        return;
                    }

                    _finished = true;
                    _lblStatus.ForeColor = _accentGreen;
                    _lblStatus.Text = "✓ RyzenTuner v" + Program.AppVersion + " installato con successo!";
                    _btnInstall.Text = "Fine";
                    _btnInstall.BackColor = _accentGreen;
                    _btnInstall.Enabled = true;

                    if (launch)
                    {
                        string exe = Path.Combine(targetDir, "RyzenTuner.exe");
                        if (File.Exists(exe))
                        {
                            try { Process.Start(new ProcessStartInfo { FileName = exe, WorkingDirectory = targetDir, UseShellExecute = true }); } catch { }
                        }
                        Close();
                    }
                });
            });
            worker.IsBackground = true;
            worker.Start();
        }
    }
}
