using System.Diagnostics;
using System.Net;
using System.Net.Http;

namespace DynamicIsland.Services;

public sealed class MediaNetworkRoute : IDisposable
{
    private readonly Uri? _proxy;
    private readonly Lazy<HttpClient> _streamClient;
    private readonly YouTubeSshTunnel? _tunnel;

    public MediaNetworkRoute(string? proxyAddress = null)
    {
        if (proxyAddress?.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase) == true &&
            YouTubeSshTunnel.TryNormalizeEndpoint(proxyAddress, out var sshEndpoint))
        {
            _tunnel = new YouTubeSshTunnel(new Uri(sshEndpoint!));
            proxyAddress = _tunnel.ProxyAddress;
        }
        if (TryNormalizeProxyAddress(proxyAddress, out var normalized) && normalized != null)
            _proxy = new Uri(normalized);

        _streamClient = new Lazy<HttpClient>(() =>
            CreateHttpClient(TimeSpan.FromMinutes(20), DecompressionMethods.None));
    }

    internal HttpClient StreamClient => _streamClient.Value;
    internal string? ProxyAddress => _proxy?.GetLeftPart(UriPartial.Authority);

    internal Task EnsureReadyAsync(CancellationToken ct)
        => _tunnel?.EnsureReadyAsync(ct) ?? Task.CompletedTask;

    internal static bool TryNormalizeYouTubeRoute(string? address, out string? normalized)
        => address?.TrimStart().StartsWith("ssh://", StringComparison.OrdinalIgnoreCase) == true
            ? YouTubeSshTunnel.TryNormalizeEndpoint(address, out normalized)
            : TryNormalizeProxyAddress(address, out normalized);

    public static bool TryNormalizeProxyAddress(string? address, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(address)) return true;

        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https" or "socks5") ||
            string.IsNullOrWhiteSpace(uri.Host) || uri.Port <= 0 ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 ||
            uri.AbsolutePath != "/")
            return false;

        normalized = uri.GetLeftPart(UriPartial.Authority);
        return true;
    }

    internal HttpClient CreateHttpClient(TimeSpan timeout, DecompressionMethods decompression = DecompressionMethods.All)
    {
        return new HttpClient(new SocketsHttpHandler
        {
            Proxy = _proxy != null ? new WebProxy(_proxy) : null,
            AutomaticDecompression = decompression,
            ConnectTimeout = TimeSpan.FromSeconds(6),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        })
        {
            Timeout = timeout
        };
    }

    internal void AddYtDlpProxyArguments(ProcessStartInfo start)
    {
        if (_proxy == null) return;

        start.ArgumentList.Add("--proxy");
        start.ArgumentList.Add(_proxy.Scheme == "socks5"
            ? new UriBuilder(_proxy) { Scheme = "socks5h" }.Uri.GetLeftPart(UriPartial.Authority)
            : _proxy.GetLeftPart(UriPartial.Authority));
    }

    public void Dispose()
    {
        _tunnel?.Dispose();
        if (_streamClient.IsValueCreated) _streamClient.Value.Dispose();
    }
}
