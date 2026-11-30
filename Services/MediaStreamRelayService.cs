using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DynamicIsland.Services;

/// <summary>
/// Локальный ретранслятор аудио и HLS для LibVLC с маршрутом и заголовками исходной площадки.
/// </summary>
public static class MediaStreamRelayService
{
    private const string RelayPrefix = "/__omniwave_relay/";
    private const int MaxPlaylistBytes = 1024 * 1024;
    private static readonly Regex HlsUriAttribute = new(@"(?<=[,:])\s*URI=""([^""]+)""", RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<string, StreamRegistration> StreamHeaders = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, RelayTarget> RelayEntries = new(StringComparer.Ordinal);
    private static readonly object RelayInitLock = new();
    private static LocalRelayServer? _server;

    internal sealed record StreamOptions(MediaNetworkRoute Route, string UserAgent, string Referer, bool IsHls = false);

    internal static void RegisterStream(string? url, StreamOptions options)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsHttp(uri)) return;

        if (StreamHeaders.Count > 200)
        {
            var now = DateTime.UtcNow;
            foreach (var kv in StreamHeaders)
            {
                if (kv.Value.ExpiresUtc <= now || StreamHeaders.Count > 120)
                    StreamHeaders.TryRemove(kv.Key, out _);
            }
        }

        StreamHeaders[url!] = new StreamRegistration(options, DateTime.UtcNow.AddHours(6));
    }

    internal static StreamOptions? GetStreamOptions(string? url)
    {
        if (url == null || !StreamHeaders.TryGetValue(url, out var entry)) return null;
        if (entry.ExpiresUtc > DateTime.UtcNow) return entry.Options;
        StreamHeaders.TryRemove(url, out _);
        return null;
    }

    internal static bool IsHlsUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
           uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

    internal static string CreateLocalMediaRelayUrl(string targetUrl, StreamOptions options)
    {
        int port = EnsureServerPort();
        var now = DateTime.UtcNow;
        if (RelayEntries.Count > 120)
        {
            foreach (var kv in RelayEntries)
            {
                if (kv.Value.ExpiresUtc <= now || RelayEntries.Count > 80)
                    RelayEntries.TryRemove(kv.Key, out _);
            }
        }

        string id = Guid.NewGuid().ToString("N")[..16];
        RelayEntries[id] = new RelayTarget(new Uri(targetUrl), options, now.AddHours(6));
        var suffix = options.IsHls || IsHlsUrl(targetUrl) ? "/index.m3u8" : "";
        return $"http://127.0.0.1:{port}{RelayPrefix}{id}{suffix}";
    }

    public static void Shutdown()
    {
        LocalRelayServer? server;
        lock (RelayInitLock)
        {
            server = _server;
            _server = null;
        }
        server?.Dispose();
    }

    private static int EnsureServerPort()
    {
        lock (RelayInitLock)
        {
            if (_server != null && _server.IsListening)
                return _server.Port;

            _server?.Dispose();
            _server = new LocalRelayServer();
            return _server.Port;
        }
    }

    private static bool IsHttp(Uri uri) => uri.Scheme is "http" or "https";

    private sealed record StreamRegistration(StreamOptions Options, DateTime ExpiresUtc);

    private sealed record RelayTarget(Uri TargetUrl, StreamOptions Options, DateTime ExpiresUtc)
    {
        public ConcurrentDictionary<string, Uri> Segments { get; } = new(StringComparer.Ordinal);
    }

    private sealed class LocalRelayServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();

        public int Port { get; }
        public bool IsListening { get; private set; }

        public LocalRelayServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            IsListening = true;
            _ = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    _ = Task.Run(() => HandleClientAsync(client, _cts.Token));
                }
            }
            catch
            {
                IsListening = false;
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                client.NoDelay = true;
                try
                {
                    await using var clientStream = client.GetStream();
                    var headerBytes = await ReadHttpHeaderBlockAsync(clientStream, ct);
                    if (headerBytes.Length == 0)
                        return;

                    string headerText = Encoding.Latin1.GetString(headerBytes);
                    var lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    if (lines.Length == 0)
                        return;

                    var reqParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                    if (reqParts.Length < 3)
                        return;

                    string method = reqParts[0].ToUpperInvariant();
                    string target = reqParts[1];

                    string? relayId = null;
                    if (target.StartsWith(RelayPrefix, StringComparison.Ordinal))
                        relayId = target[RelayPrefix.Length..];
                    else if (Uri.TryCreate(target, UriKind.Absolute, out var absUri) &&
                             absUri.AbsolutePath.StartsWith(RelayPrefix, StringComparison.Ordinal))
                        relayId = absUri.AbsolutePath[RelayPrefix.Length..];

                    if (string.IsNullOrWhiteSpace(relayId) || (method != "GET" && method != "HEAD"))
                    {
                        await WriteSimpleErrorAsync(clientStream, "400 Bad Request", ct);
                        return;
                    }

                    await HandleMediaRelayRequestAsync(clientStream, method, relayId, lines, ct);
                }
                catch { }
            }
        }

        private static async Task HandleMediaRelayRequestAsync(
            Stream clientStream,
            string method,
            string relayId,
            string[] requestLines,
            CancellationToken ct)
        {
            int qIdx = relayId.IndexOfAny(new[] { '?', '#' });
            if (qIdx >= 0)
                relayId = relayId[..qIdx];

            int slash = relayId.IndexOf('/');
            var segmentId = slash >= 0 ? relayId[(slash + 1)..] : "";
            if (slash >= 0) relayId = relayId[..slash];
            if (!RelayEntries.TryGetValue(relayId, out var entry) || entry.ExpiresUtc <= DateTime.UtcNow)
            {
                await WriteSimpleErrorAsync(clientStream, "404 Not Found", ct);
                return;
            }
            bool isRoot = segmentId is "" or "index.m3u8";
            var upstream = entry.TargetUrl;
            if (!isRoot && !entry.Segments.TryGetValue(segmentId, out upstream))
            {
                await WriteSimpleErrorAsync(clientStream, "404 Not Found", ct);
                return;
            }

            bool responseStarted = false;
            try
            {
                using var req = new HttpRequestMessage(method == "HEAD" ? HttpMethod.Head : HttpMethod.Get, upstream);
                bool isHls = (isRoot && entry.Options.IsHls) || IsHlsUrl(upstream!.AbsoluteUri);

                foreach (var line in requestLines.Skip(1))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    int colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    string hName = line[..colon].Trim();
                    string hVal = line[(colon + 1)..].Trim();

                    if (!isHls && (hName.Equals("Range", StringComparison.OrdinalIgnoreCase) ||
                        hName.Equals("If-Range", StringComparison.OrdinalIgnoreCase)))
                    {
                        req.Headers.TryAddWithoutValidation(hName, hVal);
                    }
                }

                req.Headers.TryAddWithoutValidation("User-Agent", entry.Options.UserAgent);
                req.Headers.TryAddWithoutValidation("Referer", entry.Options.Referer);

                await entry.Options.Route.EnsureReadyAsync(ct);
                using var resp = await entry.Options.Route.StreamClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                isHls |= resp.Content.Headers.ContentType?.MediaType?.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) == true;
                byte[]? playlist = null;
                if (isHls && resp.IsSuccessStatusCode && method == "GET")
                    playlist = await RewritePlaylistAsync(resp, upstream, relayId, entry, ct);

                var sb = new StringBuilder();
                int code = (int)resp.StatusCode;
                string reason = string.IsNullOrWhiteSpace(resp.ReasonPhrase) ? "OK" : resp.ReasonPhrase;
                sb.Append($"HTTP/1.1 {code} {reason}\r\n");

                if (playlist != null)
                {
                    sb.Append("Content-Type: application/vnd.apple.mpegurl\r\n");
                    sb.Append($"Content-Length: {playlist.Length}\r\n");
                }
                else if (resp.Content.Headers.ContentType != null)
                    sb.Append($"Content-Type: {resp.Content.Headers.ContentType}\r\n");
                if (!isHls && resp.Content.Headers.ContentLength.HasValue)
                    sb.Append($"Content-Length: {resp.Content.Headers.ContentLength.Value}\r\n");
                if (resp.Content.Headers.ContentRange != null)
                    sb.Append($"Content-Range: {resp.Content.Headers.ContentRange}\r\n");
                if (!isHls) sb.Append("Accept-Ranges: bytes\r\n");
                sb.Append("Connection: close\r\n\r\n");

                responseStarted = true;
                await clientStream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct);
                await clientStream.FlushAsync(ct);

                if (playlist != null)
                    await clientStream.WriteAsync(playlist, ct);
                else if (method != "HEAD")
                {
                    await using var bodyStream = await resp.Content.ReadAsStreamAsync(ct);
                    await bodyStream.CopyToAsync(clientStream, 32768, ct);
                    await clientStream.FlushAsync(ct);
                }
            }
            catch
            {
                if (!responseStarted && !ct.IsCancellationRequested)
                    await WriteSimpleErrorAsync(clientStream, "502 Bad Gateway", ct);
            }
        }

        private static async Task<byte[]> RewritePlaylistAsync(HttpResponseMessage response, Uri upstream,
            string relayId, RelayTarget entry, CancellationToken ct)
        {
            using var body = new MemoryStream();
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[8192];
            int count;
            while ((count = await source.ReadAsync(buffer, ct)) != 0)
            {
                if (body.Length + count > MaxPlaylistBytes) throw new InvalidDataException("HLS playlist is too large");
                body.Write(buffer, 0, count);
            }

            var text = Encoding.UTF8.GetString(body.GetBuffer(), 0, (int)body.Length).TrimStart('\uFEFF');
            if (!text.StartsWith("#EXTM3U", StringComparison.Ordinal))
                throw new InvalidDataException("Invalid HLS playlist");

            var baseUri = response.RequestMessage?.RequestUri ?? upstream;
            string RelayUri(string value)
            {
                if (!Uri.TryCreate(baseUri, value, out var uri) || !IsHttp(uri)) return value;
                string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri)).AsSpan(0, 12));
                if (entry.Segments.Count >= 8192 && !entry.Segments.ContainsKey(id))
                    throw new InvalidDataException("Too many HLS resources in one media session");
                entry.Segments.TryAdd(id, uri);
                return $"{RelayPrefix}{relayId}/{id}";
            }

            var output = new StringBuilder(text.Length);
            using var reader = new StringReader(text);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.StartsWith('#'))
                    line = HlsUriAttribute.Replace(line, match =>
                    {
                        var uri = match.Groups[1];
                        int index = uri.Index - match.Index;
                        return match.Value[..index] + RelayUri(uri.Value) + match.Value[(index + uri.Length)..];
                    });
                else if (!string.IsNullOrWhiteSpace(line))
                    line = RelayUri(line.Trim());
                output.AppendLine(line);
            }
            return Encoding.UTF8.GetBytes(output.ToString());
        }

        private static async Task<byte[]> ReadHttpHeaderBlockAsync(Stream stream, CancellationToken ct)
        {
            var buffer = new byte[8192];
            using var ms = new MemoryStream();
            while (ms.Length < 65536)
            {
                int read = await stream.ReadAsync(buffer, 0, buffer.Length, ct);
                if (read <= 0) break;
                ms.Write(buffer, 0, read);

                if (TryExtractHeaderBytes(ms, out var header))
                    return header;
            }
            return Array.Empty<byte>();
        }

        private static bool TryExtractHeaderBytes(MemoryStream ms, out byte[] header)
        {
            var span = ms.GetBuffer().AsSpan(0, (int)ms.Length);
            int idx = span.IndexOf("\r\n\r\n"u8);
            if (idx >= 0)
            {
                header = span[..(idx + 4)].ToArray();
                return true;
            }
            header = Array.Empty<byte>();
            return false;
        }

        private static async Task WriteSimpleErrorAsync(Stream stream, string status, CancellationToken ct)
        {
            try
            {
                var bytes = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(bytes, ct);
                await stream.FlushAsync(ct);
            }
            catch { }
        }

        public void Dispose()
        {
            IsListening = false;
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            _cts.Dispose();
        }
    }
}
