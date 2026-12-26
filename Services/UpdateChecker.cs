using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace WallpaperCycle.Services;

internal sealed record UpdateInfo(
    string TagName,
    Version Version,
    string? InstallerUrl,
    string ReleaseUrl,
    string? Notes);

internal static class UpdateChecker
{
    private const string LatestReleaseUrl = "https://api.github.com/repos/KD-git-code/wallpaper-cycler/releases/latest";
    private const string UserAgent = "WallpaperCycle";

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    internal static bool IsNewerVersion(string remoteTag, Version currentVersion, out Version? parsedRemote)
    {
        parsedRemote = null;
        if (string.IsNullOrWhiteSpace(remoteTag))
            return false;

        var cleaned = remoteTag.Trim();
        if (cleaned.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            cleaned = cleaned[1..];

        var dashIndex = cleaned.IndexOfAny(['-', '+']);
        if (dashIndex >= 0)
            cleaned = cleaned[..dashIndex];

        if (!Version.TryParse(cleaned, out var parsed))
            return false;

        parsedRemote = NormalizeVersion(parsed);
        var currentNormalized = NormalizeVersion(currentVersion);
        return parsedRemote > currentNormalized;
    }

    private static Version NormalizeVersion(Version v) =>
        new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));

    public static async Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await Http.GetAsync(LatestReleaseUrl, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                Logger.Warn($"Update check returned HTTP {(int)response.StatusCode}");
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var root = doc.RootElement;

            var tagName = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? string.Empty : string.Empty;
            var releaseUrl = root.TryGetProperty("html_url", out var urlProp) ? urlProp.GetString() ?? string.Empty : string.Empty;
            var notes = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() : null;

            var currentVersion = typeof(UpdateChecker).Assembly.GetName().Version ?? new Version(1, 0, 0);
            if (!IsNewerVersion(tagName, currentVersion, out var remoteVersion) || remoteVersion is null)
                return null;

            string? installerUrl = null;
            if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsProp.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
                    if (name is not null && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        installerUrl = asset.TryGetProperty("browser_download_url", out var dlProp)
                            ? dlProp.GetString()
                            : null;
                        if (!string.IsNullOrWhiteSpace(installerUrl))
                            break;
                    }
                }
            }

            return new UpdateInfo(tagName, remoteVersion, installerUrl, releaseUrl, notes);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Update check failed: {ex.Message}");
            return null;
        }
    }

    public static async Task DownloadAndInstallAsync(
        UpdateInfo info,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.InstallerUrl))
            throw new InvalidOperationException("No installer URL is available for this release.");

        var tempPath = Path.Combine(Path.GetTempPath(), "WallpaperCycle-Update.exe");

        using (var response = await Http.GetAsync(info.InstallerUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            var totalBytes = response.Content.Headers.ContentLength;

            await using var contentStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

            var buffer = new byte[81920];
            long totalRead = 0;
            int read;
            while ((read = await contentStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                totalRead += read;
                if (totalBytes is > 0)
                    progress?.Report((double)totalRead / totalBytes.Value);
            }
        }

        progress?.Report(1.0);
        Process.Start(new ProcessStartInfo
        {
            FileName = tempPath,
            Arguments = "/VERYSILENT /SUPPRESSMSGBOXES",
            UseShellExecute = true
        });
    }
}
