using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;

namespace MiniNotion;

public sealed record UpdateInfo(string Tag, string DownloadUrl);

/// <summary>
/// Zero-dependency GitHub Releases checker and self-replacing updater.
/// Uses 0 MB idle memory; runs only once on startup or when triggered.
/// </summary>
public static class AutoUpdater
{
    private const string LatestApiUrl = "https://api.github.com/repos/tomato332/FeatherNote/releases/latest";
    private const string AssetName = "MiniNotion.exe";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    static AutoUpdater()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("FeatherNote");
    }

    public static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 1, 0);

    public static async Task<UpdateInfo?> CheckAsync()
    {
        try
        {
            using var stream = await Http.GetStreamAsync(LatestApiUrl).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
            var root = doc.RootElement;

            if (!root.TryGetProperty("tag_name", out var tagEl)) return null;
            string tag = tagEl.GetString() ?? string.Empty;
            string verStr = tag.TrimStart('v', 'V');
            if (!Version.TryParse(verStr, out var remoteVer)) return null;
            if (remoteVer <= CurrentVersion) return null;

            if (!root.TryGetProperty("assets", out var assets)) return null;
            foreach (var asset in assets.EnumerateArray())
            {
                string? name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (!string.Equals(name, AssetName, StringComparison.OrdinalIgnoreCase)) continue;
                string? url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                if (!string.IsNullOrEmpty(url))
                    return new UpdateInfo(tag, url);
            }
        }
        catch { }
        return null;
    }

    public static async Task<bool> DownloadAndLaunchReplacerAsync(UpdateInfo info)
    {
        string? currentExe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(currentExe) || !File.Exists(currentExe))
            return false;

        string tempDir = Path.GetTempPath();
        string newExe = Path.Combine(tempDir, "FeatherNote_update.exe");
        string batPath = Path.Combine(tempDir, "feathernote_update.bat");

        using (var resp = await Http.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
        {
            resp.EnsureSuccessStatusCode();
            await using var fs = new FileStream(newExe, FileMode.Create, FileAccess.Write, FileShare.None);
            await resp.Content.CopyToAsync(fs).ConfigureAwait(false);
        }

        string bat = $"""
            @echo off
            timeout /t 2 /nobreak >nul
            move /y "{newExe}" "{currentExe}" >nul
            start "" "{currentExe}"
            del "%~f0"
            """;
        await File.WriteAllTextAsync(batPath, bat).ConfigureAwait(false);

        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"{batPath}\"",
            CreateNoWindow = true,
            UseShellExecute = false
        });
        return true;
    }
}
