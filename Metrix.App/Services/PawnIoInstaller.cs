using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;

namespace Metrix.App.Services;

/// <summary>
/// Installs PawnIO -- never silently, and never without the user seeing it. This downloads the
/// *official* signed installer straight from PawnIO's own GitHub releases (never bundles a copy,
/// so it's always whatever build is current, which matters: anti-cheat signature issues have
/// historically been fixed by updating PawnIO, not by Metrix pinning an old copy) and launches
/// it as a normal, visible installer -- the user picks "Official edition" and clicks through it
/// themselves, same as if they'd gone to pawnio.eu directly. Metrix only decides *when* to offer
/// this (from Settings, after the user opts in to real CPU temperature), never installs it on
/// its own initiative.
/// </summary>
public static class PawnIoInstaller
{
    private const string DownloadUrl = "https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe";
    private const string ExpectedSignerSubject = "CN=namazso.eu";

    public static bool IsInstalled()
    {
        try
        {
            using var service = new System.ServiceProcess.ServiceController("PawnIO");
            _ = service.Status;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Downloads the current official installer and launches it (visibly -- this is a kernel
    /// driver, so it deserves a UAC prompt and a real installer window, not a silent switch).
    /// Returns false, without launching anything, if the downloaded file isn't signed by PawnIO's
    /// own certificate -- a changed signer here would mean the download was tampered with or
    /// redirected, not that PawnIO shipped a routine update.
    /// </summary>
    public static async Task<bool> DownloadAndLaunchOfficialInstallerAsync()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), "PawnIO_setup.exe");

        using var client = new HttpClient();
        var bytes = await client.GetByteArrayAsync(DownloadUrl);
        await File.WriteAllBytesAsync(tempPath, bytes);

        if (!SignedByPawnIo(tempPath))
        {
            File.Delete(tempPath);
            return false;
        }

        Process.Start(new ProcessStartInfo(tempPath) { UseShellExecute = true });
        return true;
    }

    private static bool SignedByPawnIo(string filePath)
    {
        try
        {
#pragma warning disable SYSLIB0057 // no X509CertificateLoader equivalent exists for Authenticode-signed files
            using var cert = X509Certificate.CreateFromSignedFile(filePath);
#pragma warning restore SYSLIB0057
            return cert.Subject.Contains(ExpectedSignerSubject, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
