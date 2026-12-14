using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace OpenSMB.UI.Services;

public sealed class UpdateCheckResult
{
    public bool IsUpdateAvailable { get; init; }
    public string CurrentVersion { get; init; } = string.Empty;
    public string LatestVersion { get; init; } = string.Empty;
    public string ReleaseNotes { get; init; } = string.Empty;
    public string ReleasePageUrl { get; init; } = string.Empty;
    public string? InstallerUrl { get; init; }
    public string? InstallerFileName { get; init; }
    public long InstallerSizeBytes { get; init; }
    public string? Sha256AssetUrl { get; init; }
    public bool IsSlimPackage { get; init; }
}

public sealed class GitHubUpdaterService
{
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/yeasir19/OpenSMB/releases/latest";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("OpenSMB-Updater/1.5.5");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static bool HasGlobalDotNet8DesktopRuntime()
    {
        try
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var desktopDir = Path.Combine(programFiles, "dotnet", "shared", "Microsoft.WindowsDesktop.App");
            var netCoreDir = Path.Combine(programFiles, "dotnet", "shared", "Microsoft.NETCore.App");

            bool hasDesktop8 = Directory.Exists(desktopDir) &&
                               Directory.EnumerateDirectories(desktopDir, "8.*").Any();
            bool hasCore8 = Directory.Exists(netCoreDir) &&
                            Directory.EnumerateDirectories(netCoreDir, "8.*").Any();

            return hasDesktop8 && hasCore8;
        }
        catch
        {
            return false;
        }
    }

    public static (string? Name, string? Url, long Size, string? ShaUrl, bool IsSlim) SelectBestInstaller(
        IReadOnlyList<(string Name, string Url, long Size)> exeAssets,
        IReadOnlyDictionary<string, string> shaAssets,
        bool hasGlobalDotNet8Runtime)
    {
        if (exeAssets.Count == 0)
        {
            return (null, null, 0, null, false);
        }

        var slimAsset = exeAssets.FirstOrDefault(x => x.Name.Contains("Slim", StringComparison.OrdinalIgnoreCase));
        var fullAsset = exeAssets.FirstOrDefault(x => !x.Name.Contains("Slim", StringComparison.OrdinalIgnoreCase));

        var chosen = (hasGlobalDotNet8Runtime && !string.IsNullOrEmpty(slimAsset.Url))
            ? slimAsset
            : (!string.IsNullOrEmpty(fullAsset.Url) ? fullAsset : exeAssets[0]);

        string? shaUrl = shaAssets.TryGetValue(chosen.Name + ".sha256", out var exactSha)
            ? exactSha
            : shaAssets.Values.FirstOrDefault();

        bool isSlim = chosen.Name.Contains("Slim", StringComparison.OrdinalIgnoreCase);
        return (chosen.Name, chosen.Url, chosen.Size, shaUrl, isSlim);
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(string currentVersionText, CancellationToken ct = default)
    {
        using var resp = await Http.GetAsync(LatestReleaseApiUrl, ct);
        resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;

        var tagName = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
        var htmlUrl = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() ?? string.Empty : string.Empty;
        var notes = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? string.Empty : string.Empty;

        var exeAssets = new List<(string Name, string Url, long Size)>();
        var shaAssets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsEl.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                var dlUrl = asset.TryGetProperty("browser_download_url", out var dEl) ? dEl.GetString() : null;
                var size = asset.TryGetProperty("size", out var sEl) ? sEl.GetInt64() : 0;

                if (string.IsNullOrEmpty(dlUrl)) continue;

                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    exeAssets.Add((name, dlUrl, size));
                }
                else if (name.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
                {
                    shaAssets[name] = dlUrl;
                }
            }
        }

        var (installerName, installerUrl, installerSize, shaUrl, isSlim) =
            SelectBestInstaller(exeAssets, shaAssets, HasGlobalDotNet8DesktopRuntime());

        var currentVer = ParseVersion(currentVersionText);
        var latestVer = ParseVersion(tagName);
        bool updateAvailable = latestVer > currentVer;

        return new UpdateCheckResult
        {
            IsUpdateAvailable = updateAvailable,
            CurrentVersion = FormatVersion(currentVer),
            LatestVersion = string.IsNullOrWhiteSpace(tagName) ? FormatVersion(latestVer) : tagName,
            ReleaseNotes = notes,
            ReleasePageUrl = htmlUrl,
            InstallerUrl = installerUrl,
            InstallerFileName = installerName,
            InstallerSizeBytes = installerSize,
            Sha256AssetUrl = shaUrl,
            IsSlimPackage = isSlim
        };
    }

    public async Task<string> DownloadAndVerifyInstallerAsync(
        UpdateCheckResult update,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(update.InstallerUrl))
        {
            throw new InvalidOperationException("No Windows installer (.exe) was found in the latest GitHub release.");
        }

        var updateDir = Path.Combine(Path.GetTempPath(), "OpenSMB-Update");
        Directory.CreateDirectory(updateDir);

        var fileName = string.IsNullOrWhiteSpace(update.InstallerFileName)
            ? "OpenSMB-Setup.exe"
            : Path.GetFileName(update.InstallerFileName);
        var targetPath = Path.Combine(updateDir, fileName);

        using (var resp = await Http.GetAsync(update.InstallerUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            var totalBytes = resp.Content.Headers.ContentLength ?? update.InstallerSizeBytes;

            await using var contentStream = await resp.Content.ReadAsStreamAsync(ct);
            await using var fileStream = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

            var buffer = new byte[81920];
            long totalRead = 0;
            int read;

            while ((read = await contentStream.ReadAsync(buffer, ct)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                totalRead += read;

                if (totalBytes > 0)
                {
                    progress?.Report(Math.Clamp((double)totalRead / totalBytes * 100.0, 0, 100));
                }
            }
        }

        progress?.Report(100);

        if (!string.IsNullOrWhiteSpace(update.Sha256AssetUrl))
        {
            var shaText = await Http.GetStringAsync(update.Sha256AssetUrl, ct);
            var expectedHash = shaText.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault()?.Trim().ToLowerInvariant();

            if (!string.IsNullOrEmpty(expectedHash) && expectedHash.Length == 64)
            {
                await using var verifyStream = File.OpenRead(targetPath);
                var hashBytes = await SHA256.HashDataAsync(verifyStream, ct);
                var actualHash = Convert.ToHexString(hashBytes).ToLowerInvariant();

                if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(targetPath); } catch { }
                    throw new InvalidDataException("Downloaded installer failed SHA-256 integrity verification.");
                }
            }
        }

        return targetPath;
    }

    private static Version ParseVersion(string raw)
    {
        var cleaned = raw.Trim().TrimStart('v', 'V');
        var dashIdx = cleaned.IndexOf('-');
        if (dashIdx >= 0) cleaned = cleaned[..dashIdx];
        return Version.TryParse(cleaned, out var ver) ? ver : new Version(0, 0, 0);
    }

    private static string FormatVersion(Version ver) => $"v{ver.Major}.{ver.Minor}.{Math.Max(ver.Build, 0)}";
}
