using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;

namespace Metrix.App.Services;

public sealed record UpdateInfo(string Version, string InstallerDownloadUrl);

/// <summary>
/// Checks GitHub Releases for a newer Metrix version and downloads the installer for it.
/// Never installs anything itself -- App.xaml.cs decides when to run the downloaded installer
/// (always with the app visibly closing/relaunching, never silently behind the user's back).
/// Distribution is GitHub-only: this is the same releases page a user would check by hand.
/// </summary>
public static class UpdateChecker
{
    private const string ReleasesApiUrl = "https://api.github.com/repos/davidfores-dev/Metrix/releases/latest";
    private const string InstallerAssetSuffix = "Setup.exe";

    public static async Task<UpdateInfo?> CheckAsync()
    {
        try
        {
            using var client = new HttpClient();
            // The GitHub API rejects requests with no User-Agent.
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Metrix-App", CurrentVersion.ToString()));
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using var response = await client.GetAsync(ReleasesApiUrl);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var stream = await response.Content.ReadAsStreamAsync();
            using var json = await JsonDocument.ParseAsync(stream);
            var root = json.RootElement;

            var tagName = root.GetProperty("tag_name").GetString();
            if (tagName is null || !TryParseVersion(tagName, out var latestVersion))
            {
                return null;
            }

            if (latestVersion <= CurrentVersion)
            {
                return null;
            }

            foreach (var asset in root.GetProperty("assets").EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString();
                if (name is null || !name.EndsWith(InstallerAssetSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var downloadUrl = asset.GetProperty("browser_download_url").GetString();
                if (downloadUrl is not null)
                {
                    return new UpdateInfo(latestVersion.ToString(3), downloadUrl);
                }
            }

            return null;
        }
        catch
        {
            // No network, API rate limit, malformed response, etc. -- never block startup over this.
            return null;
        }
    }

    public static async Task<string?> DownloadInstallerAsync(UpdateInfo update)
    {
        try
        {
            using var client = new HttpClient();
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Metrix-App", CurrentVersion.ToString()));

            var bytes = await client.GetByteArrayAsync(update.InstallerDownloadUrl);
            var path = Path.Combine(Path.GetTempPath(), $"Metrix-{update.Version}-Setup.exe");
            await File.WriteAllBytesAsync(path, bytes);
            return path;
        }
        catch
        {
            return null;
        }
    }

    private static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);

    private static bool TryParseVersion(string tagName, out Version version)
    {
        var text = tagName.StartsWith('v') ? tagName[1..] : tagName;
        return Version.TryParse(text, out version!);
    }
}
