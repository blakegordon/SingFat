using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SingFat.WinFsp;

/// <summary>
/// Port addition: detects whether the WinFsp runtime (native DLL + kernel driver package) is installed.
/// The managed <c>winfsp-msil.dll</c> binding ships as a NuGet package and is only a wrapper; it fails with an
/// obscure <see cref="DllNotFoundException"/>/<see cref="TypeInitializationException"/> when WinFsp itself is missing.
/// Checking up front lets the host print an actionable message instead.
/// </summary>
internal static class WinFspInstallation
{
    internal const string InstallCommand =
        "winget install --id WinFsp.WinFsp --exact --override \"ADDLOCAL=ALL /qb\"";

    internal const string DownloadUrl = "https://github.com/winfsp/winfsp/releases";

    /// <summary>Returns <c>true</c> if the native WinFsp DLL for this process architecture is present.</summary>
    internal static bool TryFindNativeLibrary(out string path)
    {
        string dllName = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X86 => "winfsp-x86.dll",
            Architecture.Arm64 => "winfsp-a64.dll",
            _ => "winfsp-x64.dll",
        };

        // The WinFsp MSI is 32-bit and records InstallDir under WOW6432Node; also accept a 64-bit key.
        foreach (RegistryView view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            try
            {
                using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using RegistryKey? key = baseKey.OpenSubKey(@"SOFTWARE\WinFsp");
                if (key?.GetValue("InstallDir") is string installDir)
                {
                    string candidate = Path.Combine(installDir, "bin", dllName);
                    if (File.Exists(candidate))
                    {
                        path = candidate;
                        return true;
                    }
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                // Treat an unreadable key as "not found"; the caller prints install guidance.
            }
        }

        path = string.Empty;
        return false;
    }

    internal static string MissingMessage =>
        "WinFsp is not installed (or its native library could not be found), so SingFat cannot mount a drive letter." +
        Environment.NewLine +
        "Install it with:" + Environment.NewLine +
        "  " + InstallCommand + Environment.NewLine +
        "or download it from " + DownloadUrl + "." + Environment.NewLine +
        "The SingFat command-line tool (probe/format/copy/ls/info) does not need WinFsp.";
}
