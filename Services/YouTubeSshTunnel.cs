using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace DynamicIsland.Services;

internal sealed class YouTubeSshTunnel : IDisposable
{
    private static readonly Regex UserName = new("^[a-zA-Z0-9_][a-zA-Z0-9_.-]{0,63}$", RegexOptions.CultureInvariant);
    private readonly Uri _endpoint;
    private readonly object _lock = new();
    private Process? _process;
    private Task? _startup;
    private long _retryAfter;
    private bool _disposed;

    public string ProxyAddress { get; }
    private int Port { get; }

    public YouTubeSshTunnel(Uri endpoint)
    {
        _endpoint = endpoint;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
        ProxyAddress = $"socks5://127.0.0.1:{Port}";
    }

    public static bool TryNormalizeEndpoint(string? input, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(input)) return true;

        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != "ssh" || !UserName.IsMatch(uri.UserInfo) ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            uri.Host.StartsWith('-') || uri.Port == 0 ||
            uri.AbsolutePath is not ("" or "/") ||
            uri.Query.Length > 0 || uri.Fragment.Length > 0)
            return false;

        string host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.DnsSafeHost}]" : uri.IdnHost;
        string port = uri.Port > 0 && uri.Port != 22 ? $":{uri.Port}" : "";
        normalized = $"ssh://{uri.UserInfo}@{host}{port}";
        return true;
    }

    public Task EnsureReadyAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Task pending;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_startup is { IsCompletedSuccessfully: true } && _process is { HasExited: false })
                return Task.CompletedTask;

            if (_startup == null || (_startup.IsCompleted && Environment.TickCount64 >= _retryAfter))
            {
                StopProcess();
                _startup = StartAsync();
            }
            pending = _startup;
        }
        return pending.WaitAsync(ct);
    }

    private async Task StartAsync()
    {
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? startupError = null;
        try
        {
            var process = new Process
            {
                StartInfo = BuildStartInfo(),
                EnableRaisingEvents = true
            };
            _process = process;
            process.Exited += (_, _) => ready.TrySetResult(false);
            process.ErrorDataReceived += (_, args) =>
            {
                if (args.Data == null) return;
                if (args.Data.StartsWith($"debug1: Local forwarding listening on 127.0.0.1 port {Port}.", StringComparison.Ordinal))
                    ready.TrySetResult(true);
                else if (args.Data.Contains("Host key verification failed", StringComparison.OrdinalIgnoreCase))
                    startupError = "Ключ SSH-сервера не подтверждён. Проверьте его отпечаток в OpenSSH.";
                else if (args.Data.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
                    startupError = "SSH-сервер отклонил вход по ключу.";
                else if (args.Data.Contains("Connection refused", StringComparison.OrdinalIgnoreCase) ||
                         args.Data.Contains("Could not resolve hostname", StringComparison.OrdinalIgnoreCase))
                    startupError = "SSH-сервер недоступен по указанному адресу.";
            };

            process.Start();
            process.BeginErrorReadLine();
            if (!await ready.Task.WaitAsync(TimeSpan.FromSeconds(9)))
            {
                process.WaitForExit();
                throw new IOException(startupError ?? "Не удалось открыть SSH-туннель для YouTube.");
            }
        }
        catch (Exception ex)
        {
            lock (_lock)
            {
                _retryAfter = Environment.TickCount64 + 5000;
                StopProcess();
            }
            if (ex is TimeoutException)
                throw new IOException("SSH-сервер не открыл туннель за 9 секунд.", ex);
            if (ex is System.ComponentModel.Win32Exception)
                throw new IOException("Не удалось запустить клиент OpenSSH.", ex);
            throw;
        }
    }

    private ProcessStartInfo BuildStartInfo()
    {
        var sshExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH", "ssh.exe");
        if (!File.Exists(sshExe))
            throw new IOException("Установите компонент «Клиент OpenSSH» в Windows для подключения по SSH.");

        var info = new ProcessStartInfo
        {
            FileName = sshExe,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true
        };
        var port = _endpoint.Port < 0 ? 22 : _endpoint.Port;
        string[] args =
        [
            "-v", "-n", "-N", "-T", "-F", "NUL",
            "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
            "-o", "PreferredAuthentications=publickey",
            "-o", "ExitOnForwardFailure=yes", "-o", "ConnectTimeout=7",
            "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=2",
            "-D", $"127.0.0.1:{Port}",
            "-p", port.ToString(CultureInfo.InvariantCulture),
            "-l", _endpoint.UserInfo, "--", _endpoint.DnsSafeHost
        ];
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    private void StopProcess()
    {
        var process = _process;
        _process = null;
        if (process == null) return;

        try
        {
            if (!process.HasExited) process.Kill();
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        finally
        {
            process.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            StopProcess();
        }
    }
}
