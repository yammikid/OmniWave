using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace DynamicIsland.Services;

public class YtDlpMusicProvider : IMusicProvider
{
    private readonly string _prefix;
    private readonly string _brandColor;
    private readonly MediaNetworkRoute? _route;

    public string Name { get; }
    public string BrandKey { get; }
    internal string? LastResolveError { get; private set; }

    public YtDlpMusicProvider(string name, string brandKey, string searchPrefix, string brandColor, MediaNetworkRoute? route = null)
    {
        Name = name;
        BrandKey = brandKey;
        _prefix = searchPrefix; // "scsearch" для SoundCloud, "ytsearch" для YouTube
        _brandColor = brandColor;
        _route = route;
    }

    public async Task<List<TrackItem>> SearchAsync(string query, int limit = 8, CancellationToken ct = default)
    {
        var results = new List<TrackItem>();
        if (string.IsNullOrWhiteSpace(query)) return results;

        var target = $"{_prefix}{limit}:{query.Trim()}";
        var (output, _) = await RunYtDlpAsync(
            ["--flat-playlist", "--dump-json", "--no-warnings", "--ignore-errors", "--socket-timeout", "5", "--retries", "0"],
            ct, target, _route);
        if (string.IsNullOrWhiteSpace(output)) return results;

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;

                string id = "";
                if (root.TryGetProperty("id", out var idEl))
                {
                    id = idEl.ValueKind == JsonValueKind.String
                        ? (idEl.GetString() ?? "")
                        : (idEl.ValueKind == JsonValueKind.Number ? idEl.GetRawText() : "");
                }
                string title = root.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "Без названия" : "Без названия";
                string artist = root.TryGetProperty("uploader", out var uEl) && !string.IsNullOrWhiteSpace(uEl.GetString())
                    ? uEl.GetString()!
                    : (root.TryGetProperty("channel", out var chEl) && !string.IsNullOrWhiteSpace(chEl.GetString())
                        ? chEl.GetString()!
                        : Name);

                string url = "";
                if (root.TryGetProperty("webpage_url", out var wpEl) && !string.IsNullOrWhiteSpace(wpEl.GetString()))
                    url = wpEl.GetString()!;
                else if (root.TryGetProperty("url", out var urlEl))
                    url = urlEl.GetString() ?? "";

                if (string.IsNullOrWhiteSpace(url)) continue;
                if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase) && BrandKey == "youtube" && !string.IsNullOrEmpty(id))
                    url = $"https://www.youtube.com/watch?v={id}";

                string cover = "";
                if (root.TryGetProperty("thumbnail", out var thEl) && thEl.ValueKind == JsonValueKind.String)
                    cover = thEl.GetString() ?? "";
                else if (root.TryGetProperty("thumbnails", out var thArr) &&
                         thArr.ValueKind == JsonValueKind.Array && thArr.GetArrayLength() > 0)
                {
                    foreach (var th in thArr.EnumerateArray())
                    {
                        var thId = th.TryGetProperty("id", out var tidEl) ? tidEl.GetString() : null;
                        var tuStr = th.TryGetProperty("url", out var tu) ? tu.GetString() : null;
                        if (string.IsNullOrWhiteSpace(tuStr)) continue;
                        if (string.Equals(thId, "original", StringComparison.OrdinalIgnoreCase)) continue;
                        cover = tuStr;
                    }
                    if (string.IsNullOrWhiteSpace(cover))
                    {
                        var last = thArr[thArr.GetArrayLength() - 1];
                        if (last.TryGetProperty("url", out var tu)) cover = tu.GetString() ?? "";
                    }
                }
                if (!string.IsNullOrWhiteSpace(cover))
                    cover = cover.Replace("-original.", "-t500x500.", StringComparison.OrdinalIgnoreCase);

                double sec = root.TryGetProperty("duration", out var durEl) && durEl.ValueKind == JsonValueKind.Number
                    ? durEl.GetDouble()
                    : 0;

                results.Add(new TrackItem
                {
                    Id = id,
                    Source = Name,
                    BrandKey = BrandKey,
                    BrandColor = _brandColor,
                    Title = title,
                    Artist = artist,
                    PageUrl = url,
                    CoverUrl = cover,
                    Duration = TimeSpan.FromSeconds(sec)
                });
            }
            catch { }
        }

        return results;
    }

    public async Task<string?> ResolveStreamUrlAsync(TrackItem track, CancellationToken ct = default)
    {
        LastResolveError = null;
        var (output, error) = await RunYtDlpAsync(
            ["-f", "bestaudio[ext=m4a]/bestaudio/best", "--socket-timeout", "7", "--retries", "0", "--no-playlist", "--no-warnings", "-g"],
            ct, track.PageUrl, _route);
        LastResolveError = error;
        return output?.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.StartsWith("http", StringComparison.OrdinalIgnoreCase));
    }

    public static async Task<(bool Available, string Info)> CheckYtDlpAsync(CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            var (output, _) = await RunYtDlpAsync(["--version"], timeoutCts.Token);
            var version = output?.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .FirstOrDefault(l => !string.IsNullOrWhiteSpace(l));

            if (!string.IsNullOrWhiteSpace(version))
                return (true, $"yt-dlp найден (версия {version})");

            return (false, "yt-dlp ответил пустым выводом.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "Превышен таймаут проверки yt-dlp.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private const string YtDlpLatestReleaseUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";
    private static readonly SemaphoreSlim YtDlpDownloadGate = new(1, 1);

    public static string YouTubeCookiesPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "OmniWave",
        "yt_cookies.txt");

    public static bool HasYouTubeCookies
    {
        get
        {
            try
            {
                return File.Exists(YouTubeCookiesPath) && new FileInfo(YouTubeCookiesPath).Length > 32;
            }
            catch
            {
                return false;
            }
        }
    }

    private static bool IsYouTubeTarget(string target)
    {
        if (target.StartsWith("ytsearch", StringComparison.OrdinalIgnoreCase)) return true;
        return Uri.TryCreate(target, UriKind.Absolute, out var uri) &&
            (uri.Host is "youtube.com" or "youtu.be" || uri.Host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase));
    }

    public static void SaveNetscapeCookies(
        IEnumerable<(string Domain, bool IncludeSubdomains, string Path, bool Secure, long Expiry, string Name, string Value)> cookies)
    {
        var dir = Path.GetDirectoryName(YouTubeCookiesPath)!;
        Directory.CreateDirectory(dir);

        var sb = new StringBuilder();
        sb.AppendLine("# Netscape HTTP Cookie File");
        sb.AppendLine("# Exported by OmniWave");
        foreach (var c in cookies)
        {
            if (string.IsNullOrWhiteSpace(c.Domain) || string.IsNullOrWhiteSpace(c.Name))
                continue;
            string dom = c.Domain.Trim();
            string sub = (c.IncludeSubdomains || dom.StartsWith('.')) ? "TRUE" : "FALSE";
            string path = string.IsNullOrWhiteSpace(c.Path) ? "/" : c.Path;
            string sec = c.Secure ? "TRUE" : "FALSE";
            string cleanVal = (c.Value ?? "").Replace("\r", "").Replace("\n", "").Replace("\t", " ");
            sb.AppendLine($"{dom}\t{sub}\t{path}\t{sec}\t{c.Expiry}\t{c.Name}\t{cleanVal}");
        }

        File.WriteAllText(YouTubeCookiesPath, sb.ToString(), new UTF8Encoding(false));
    }

    public static void ClearYouTubeCookies()
    {
        try
        {
            if (File.Exists(YouTubeCookiesPath))
                File.Delete(YouTubeCookiesPath);
        }
        catch { }
    }

    private static string AppDataYtDlpPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "OmniWave",
        "tools",
        "yt-dlp.exe");

    private static string? FindExistingYtDlpExecutable()
    {
        var baseExe = Path.Combine(AppContext.BaseDirectory, "yt-dlp.exe");
        if (File.Exists(baseExe)) return baseExe;

        var appDataExe = AppDataYtDlpPath;
        if (File.Exists(appDataExe)) return appDataExe;

        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localApp))
        {
            var winGetLink = Path.Combine(localApp, "Microsoft", "WinGet", "Links", "yt-dlp.exe");
            if (File.Exists(winGetLink)) return winGetLink;

            var winGetPkgRoot = Path.Combine(localApp, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(winGetPkgRoot))
            {
                try
                {
                    foreach (var pkgDir in Directory.EnumerateDirectories(winGetPkgRoot, "yt-dlp*"))
                    {
                        var candidate = Path.Combine(pkgDir, "yt-dlp.exe");
                        if (File.Exists(candidate)) return candidate;
                    }
                }
                catch { }
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim().Trim('"'), "yt-dlp.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch { }
            }
        }

        return null;
    }

    public static string ResolveYtDlpExecutable()
        => FindExistingYtDlpExecutable() ?? "yt-dlp";

    public static async Task<string> EnsureYtDlpExecutableAsync(CancellationToken ct = default)
    {
        var existing = FindExistingYtDlpExecutable();
        if (existing != null) return existing;

        await YtDlpDownloadGate.WaitAsync(ct);
        try
        {
            existing = FindExistingYtDlpExecutable();
            if (existing != null) return existing;

            var targetPath = AppDataYtDlpPath;
            var dir = Path.GetDirectoryName(targetPath)!;
            Directory.CreateDirectory(dir);
            var partPath = targetPath + ".part";

            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("OmniWave/1.0");
            using var resp = await http.GetAsync(YtDlpLatestReleaseUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.IsSuccessStatusCode)
            {
                await using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    await resp.Content.CopyToAsync(fs, ct);
                }

                if (new FileInfo(partPath).Length > 1_000_000)
                {
                    File.Move(partPath, targetPath, overwrite: true);
                    return targetPath;
                }
                try { File.Delete(partPath); } catch { }
            }
        }
        catch { }
        finally
        {
            YtDlpDownloadGate.Release();
        }

        return ResolveYtDlpExecutable();
    }

    internal static ProcessStartInfo BuildStartInfo(string exe, IReadOnlyList<string> arguments,
        string? target = null, MediaNetworkRoute? route = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        route?.AddYtDlpProxyArguments(psi);
        if (target != null && IsYouTubeTarget(target) && HasYouTubeCookies)
        {
            psi.ArgumentList.Add("--cookies");
            psi.ArgumentList.Add(YouTubeCookiesPath);
        }
        foreach (var arg in arguments) psi.ArgumentList.Add(arg);
        if (target != null)
        {
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(target);
        }
        return psi;
    }

    private static async Task<(string? Output, string? Error)> RunYtDlpAsync(IReadOnlyList<string> arguments,
        CancellationToken ct, string? target = null, MediaNetworkRoute? route = null)
    {
        if (route != null) await route.EnsureReadyAsync(ct);
        var exe = await EnsureYtDlpExecutableAsync(ct);
        ct.ThrowIfCancellationRequested();
        var psi = BuildStartInfo(exe, arguments, target, route);

        Process? proc;
        try
        {
            proc = Process.Start(psi);
        }
        catch (Win32Exception)
        {
            throw new InvalidOperationException(
                "Не найден yt-dlp. Установите его командой 'winget install yt-dlp.yt-dlp' или положите yt-dlp.exe рядом с программой.");
        }

        if (proc == null) return (null, null);

        using (proc)
        {
            using var reg = ct.Register(() =>
            {
                try { if (!proc.HasExited) proc.Kill(true); } catch { }
            });

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            var stderr = await stderrTask;
            var stdout = await stdoutTask;

            if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout))
                return (stdout, null);

            var errors = stderr.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var error = errors.LastOrDefault(l => l.Contains("ERROR:", StringComparison.OrdinalIgnoreCase)) ?? errors.LastOrDefault();
            return (stdout, error?.Trim());
        }
    }
}
