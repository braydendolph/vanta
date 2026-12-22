using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;

namespace Vanta.Services;

/// <summary>
/// In-app updates from GitHub Releases: compares this build with the latest release and, when it is
/// newer, downloads its VantaSetup.exe and runs it silently. Setup closes Vanta, replaces the files,
/// keeps every setting (config.ini lives in %LOCALAPPDATA%\Vanta) and opens Vanta again.
/// </summary>
public static class Updater
{
    private const string LatestApi = "https://api.github.com/repos/braydendolph/vanta/releases/latest";

    public sealed record Release(Version Version, string Tag, string SetupUrl, long Size);

    public static Version Current
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    /// <summary>Started once at launch so the Home and About pages can show the result.</summary>
    public static Task<Release?> Latest { get; private set; } = Task.FromResult<Release?>(null);

    public static void StartBackgroundCheck() => Latest = CheckAsync();

    private static HttpClient NewClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"Vanta/{Current}");
        return http;
    }

    /// <summary>The latest release if it is newer than this build; null if up to date or offline.</summary>
    public static async Task<Release?> CheckAsync()
    {
        try
        {
            using var http = NewClient();
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            using var doc = JsonDocument.Parse(await http.GetStringAsync(LatestApi).ConfigureAwait(false));
            var root = doc.RootElement;
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var v)) return null;
            v = new Version(v.Major, v.Minor, Math.Max(0, v.Build));
            if (v <= Current) return null;
            foreach (var a in root.GetProperty("assets").EnumerateArray())
            {
                if (string.Equals(a.GetProperty("name").GetString(), "VantaSetup.exe", StringComparison.OrdinalIgnoreCase))
                    return new Release(v, tag, a.GetProperty("browser_download_url").GetString() ?? "", a.GetProperty("size").GetInt64());
            }
        }
        catch { }
        return null;
    }

    /// <summary>Downloads the setup and runs it silently; Vanta closes and reopens on the new version.</summary>
    public static async Task InstallAsync(Release r, IProgress<double>? progress = null)
    {
        var file = Path.Combine(Path.GetTempPath(), $"VantaSetup-{r.Version}.exe");
        using (var http = NewClient())
        using (var resp = await http.GetAsync(r.SetupUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
        {
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? r.Size;
            await using var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            await using var dst = File.Create(file);
            var buf = new byte[81920];
            long done = 0;
            int n;
            while ((n = await src.ReadAsync(buf).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n)).ConfigureAwait(false);
                done += n;
                if (total > 0) progress?.Report((double)done / total);
            }
        }
        if (new FileInfo(file).Length < 1_000_000) throw new InvalidOperationException("The download looks incomplete.");
        Process.Start(new ProcessStartInfo(file, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /UPDATE=1") { UseShellExecute = true });
    }
}
