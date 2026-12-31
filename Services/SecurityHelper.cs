using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace RyzenTuner.Services;

/// <summary>
/// Central Windows security helper for elevated (requireAdministrator) operations:
/// - Full System32 binary resolution (prevents binary planting via AppBase/CWD).
/// - Strict HTTPS &amp; GitHub host pinning.
/// - De-elevated browser/folder launching via desktop explorer.exe (prevents child browser Admin inheritance).
/// - Authenticode WinVerifyTrust signature validation for downloaded drivers/installers.
/// - Admin-only ACL staging directory creation (prevents TOCTOU tampering by non-admin processes).
/// - Reserved Windows filename rejection.
/// </summary>
public static class SecurityHelper
{
    private static readonly HashSet<string> TrustedGitHubHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "raw.githubusercontent.com",
        "codeload.github.com"
    };

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string System32Exe(string relativeExePath)
        => Path.Combine(Environment.SystemDirectory, relativeExePath);

    public static string PowerShellExePath
        => Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");

    public static string SchtasksExePath => System32Exe("schtasks.exe");
    public static string ShutdownExePath => System32Exe("shutdown.exe");

    public static bool IsTrustedGitHubHttpsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        return TrustedGitHubHosts.Contains(uri.Host);
    }

    /// <summary>
    /// Verifies that a URL points to the official Hypekagest/RyzenTuner GitHub repository paths
    /// or GitHub's release-asset CDN hosts (objects/release-assets.githubusercontent.com, which do not
    /// carry repo paths; artifact integrity and origin authenticity are cryptographically enforced by
    /// the offline ECDSA P-256 signature on checksums.txt.sig).
    /// </summary>
    public static bool IsTrustedRyzenTunerReleaseUrl(string? url, string repoOwner = "Hypekagest", string repoName = "RyzenTuner")
    {
        if (!IsTrustedGitHubHttpsUrl(url)) return false;
        if (!Uri.TryCreate(url!.Trim(), UriKind.Absolute, out var uri)) return false;

        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("codeload.github.com", StringComparison.OrdinalIgnoreCase))
        {
            string expectedPrefix = $"/{repoOwner}/{repoName}/";
            return uri.AbsolutePath.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase);
        }

        if (uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
        {
            string expectedApiPrefix = $"/repos/{repoOwner}/{repoName}/";
            return uri.AbsolutePath.StartsWith(expectedApiPrefix, StringComparison.OrdinalIgnoreCase);
        }

        // GitHub release asset CDN hosts (signed short-lived asset URLs served by GitHub Releases)
        return uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    public static readonly IReadOnlySet<string> TrustedZenStatesCoreSha256 = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // Official SignPath-signed ZenStates-Core.dll bundled with RyzenTuner
        "f918def302a1375afcc47ef6a780f136ad28c96621893c60f1adb9b671668e7e",
        // Official SignPath-signed ZenStates-Core.dll from irusanov/ZenTimings v144.797
        "113dfe1d8865b97872cb1186a80cedd04251468b4d032716c562211760e6d8e7"
    };

    public static readonly IReadOnlySet<string> TrustedPawnIoSetupSha256 = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // Official namazso/Microsoft-signed PawnIO_setup.exe bundled with RyzenTuner
        "1f519a22e47187f70a1379a48ca604981c4fcf694f4e65b734aaa74a9fba3032"
    };

    public static string ComputeFileSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Verifies that ZenStates-Core.dll is not a symlink/reparse point and matches an exact pinned SHA-256 hash
    /// (never falls back to arbitrary third-party Authenticode certificates).
    /// </summary>
    public static bool VerifyTrustedZenStatesCoreDll(string dllPath, out string computedHash)
    {
        computedHash = string.Empty;
        if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath)) return false;
        try
        {
            if ((File.GetAttributes(dllPath) & FileAttributes.ReparsePoint) != 0) return false;
            computedHash = ComputeFileSha256(dllPath);
            return TrustedZenStatesCoreSha256.Contains(computedHash);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Verifies PawnIO_setup.exe via pinned SHA-256 or valid Windows Authenticode digital signature.
    /// </summary>
    public static bool VerifyTrustedPawnIoSetupExe(string exePath, out string computedHash)
    {
        computedHash = string.Empty;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return false;
        try
        {
            computedHash = ComputeFileSha256(exePath);
            if (TrustedPawnIoSetupSha256.Contains(computedHash)) return true;
            return VerifyAuthenticodeSignature(exePath);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsSafeExternalHttpsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(uri.Host);
    }

    public static bool IsReservedWindowsFilename(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return true;
        string stem = Path.GetFileNameWithoutExtension(fileName).Trim().TrimEnd('.');
        return ReservedWindowsNames.Contains(stem);
    }

    public static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    /// <summary>
    /// Creates or hardens an update/staging directory under %ProgramData%\RyzenTuner so ONLY SYSTEM and Administrators
    /// have write access (preventing medium-integrity TOCTOU tampering).
    /// Rejects reparse points/junctions and fails closed when requireAdminProtection is true and caller is not elevated.
    /// </summary>
    public static string EnsureAdminOnlyStagingDirectory(string subFolderName, bool requireAdminProtection = true)
    {
        bool isAdmin = IsRunningAsAdministrator();
        if (requireAdminProtection && !isAdmin)
        {
            throw new UnauthorizedAccessException("Admin-only staging directory requires Administrator privileges.");
        }

        string parentRoot = isAdmin
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RyzenTuner")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RyzenTuner");
        string baseRoot = Path.Combine(parentRoot, subFolderName);

        if (Directory.Exists(parentRoot) && (File.GetAttributes(parentRoot) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Blocked untrusted reparse point/junction at '{parentRoot}'.");
        if (Directory.Exists(baseRoot) && (File.GetAttributes(baseRoot) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Blocked untrusted reparse point/junction at '{baseRoot}'.");

        var dirInfo = Directory.CreateDirectory(baseRoot);
        if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Blocked untrusted reparse point/junction at '{baseRoot}'.");

        if (isAdmin)
        {
            var sec = new DirectorySecurity();
            sec.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            sec.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            dirInfo.SetAccessControl(sec);
        }
        return baseRoot;
    }

    /// <summary>
    /// Returns true if the given path resides inside a standard Windows protected folder (%ProgramFiles%).
    /// </summary>
    public static bool IsInProtectedProgramFiles(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            string full = Path.GetFullPath(path);
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            return (!string.IsNullOrEmpty(pf) && full.StartsWith(pf.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) ||
                   (!string.IsNullOrEmpty(pf86) && full.StartsWith(pf86.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    /// <summary>
    /// Opens an HTTPS URL using desktop explorer.exe so the browser runs at Medium Integrity
    /// instead of inheriting Administrator privileges from RyzenTuner.exe.
    /// </summary>
    public static bool OpenHttpsUrlDeElevated(string url)
    {
        if (!IsSafeExternalHttpsUrl(url)) return false;
        return LaunchViaExplorerDeElevated(url.Trim());
    }

    /// <summary>
    /// Opens a local file or folder via desktop explorer.exe (Medium Integrity, never elevated).
    /// </summary>
    public static bool OpenLocalPathDeElevated(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        try
        {
            string canonical = Path.GetFullPath(fullPath);
            if (!File.Exists(canonical) && !Directory.Exists(canonical)) return false;
            return LaunchViaExplorerDeElevated(canonical);
        }
        catch { return false; }
    }

    private static bool LaunchViaExplorerDeElevated(string target)
    {
        try
        {
            // explorer.exe delegates ShellExecute to the existing medium-integrity desktop shell instance!
            string explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var psi = new ProcessStartInfo
            {
                FileName = explorerPath,
                UseShellExecute = false
            };
            psi.ArgumentList.Add(target);
            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // --- Authenticode Signature Verification (WinVerifyTrust via wintrust.dll) ---
    private static readonly Guid WintrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private const uint WtdUiNone = 2;
    private const uint WtdRevokeWholeChain = 1;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionVerify = 1;
    private const uint WtdStateActionClose = 2;
    private const uint WtdProvFlagsRevocationCheckChain = 0x00000040;
    private const uint WtdProvFlagsCacheOnlyUrlRetrieval = 0x00001000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, [MarshalAs(UnmanagedType.LPStruct)] Guid pgActionID, ref WINTRUST_DATA pWVTData);

    /// <summary>
    /// Verifies that a Windows executable/driver installer has a valid, trusted Authenticode digital signature
    /// with cached chain revocation checking and proper native struct teardown (zero native heap leak).
    /// </summary>
    public static bool VerifyAuthenticodeSignature(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return false;
        IntPtr fileInfoPtr = IntPtr.Zero;
        bool structPopulated = false;
        try
        {
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = Path.GetFullPath(filePath),
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero
            };
            fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);
            structPopulated = true;

            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = WtdUiNone,
                fdwRevocationChecks = WtdRevokeWholeChain,
                dwUnionChoice = WtdChoiceFile,
                pFile = fileInfoPtr,
                dwStateAction = WtdStateActionVerify,
                dwProvFlags = WtdProvFlagsRevocationCheckChain | WtdProvFlagsCacheOnlyUrlRetrieval
            };

            int result = WinVerifyTrust(IntPtr.Zero, WintrustActionGenericVerifyV2, ref data);
            data.dwStateAction = WtdStateActionClose;
            WinVerifyTrust(IntPtr.Zero, WintrustActionGenericVerifyV2, ref data);
            return result == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (fileInfoPtr != IntPtr.Zero)
            {
                if (structPopulated) Marshal.DestroyStructure<WINTRUST_FILE_INFO>(fileInfoPtr);
                Marshal.FreeHGlobal(fileInfoPtr);
            }
        }
    }
}
