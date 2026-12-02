using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

public sealed class ServiceSelfCheck : IDisposable
{
    private readonly HttpClient _torClient;
    private readonly ILogger<ServiceSelfCheck> _logger;
    private readonly TorHostSettings _settings;
    private readonly string _torPath;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly object _gate = new();
    private readonly Dictionary<string, Timer> _timers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _running = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _onionWarningDone = new(StringComparer.OrdinalIgnoreCase);

    private const string SocksHost = "127.0.0.1";
    private const int SocksPort = 9050;
    private const string SocksProxy = "socks5://127.0.0.1:9050";

    public ServiceSelfCheck(TorHostSettings settings, ILogger<ServiceSelfCheck> logger)
    {
        _settings = settings;
        _logger = logger;
        _torPath = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Tor"));

        var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy(new Uri(SocksProxy)),
            UseProxy = true,

            // ВАЖНО: раньше здесь было ConnectTimeout = 15s, из-за чего SOCKS5 CONNECT
            // обрывался ровно через 15 секунд. Tor строит цепочку к .onion (особенно
            // через bridge/snowflake) часто дольше, поэтому внешний тест падал с
            // "An error occurred while establishing a connection to the proxy tunnel"
            // даже когда сервис реально открывался в браузере.
            ConnectTimeout = System.Threading.Timeout.InfiniteTimeSpan
        };

        _torClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(5)
        };

        _logger.LogInformation(
            "[SELFCHECK] HTTP client via {Proxy} initialized (connect timeout=infinite, request timeout={Timeout})",
            SocksProxy,
            _torClient.Timeout);
    }

    public void Start()
    {
        foreach (var service in _settings.Services.Where(s => s.Enabled))
        {
            var check = service.SelfCheck;
            if (check is null || !check.Enabled)
            {
                _logger.LogInformation("[SELFCHECK] {Service}: disabled", service.Name);
                continue;
            }

            var interval = TimeSpan.FromSeconds(Math.Max(5, check.IntervalSeconds));
            var timer = new Timer(_ => _ = RunAsync(service), null, TimeSpan.FromSeconds(10), interval);
            lock (_gate)
                _timers[service.Name] = timer;

            _logger.LogInformation(
                "[SELFCHECK] {Service}: enabled interval={Interval}s mode={Mode} timeout={Timeout}s retries={Retries}, hidden={Hidden}->{LocalAddress}:{LocalPort}",
                service.Name,
                interval.TotalSeconds,
                NormalizeMode(check.Mode),
                ExternalTimeout(check).TotalSeconds,
                Math.Clamp(check.Retries + 1, 1, 10),
                service.HiddenServicePort,
                service.LocalAddress,
                service.LocalPort);
        }
    }

    private async Task RunAsync(TorServiceSettings service)
    {
        if (_shutdownCts.IsCancellationRequested)
            return;

        lock (_gate)
        {
            if (!_running.Add(service.Name))
                return;
        }

        try
        {
            await CheckInternalAsync(service).ConfigureAwait(false);
            await CheckExternalAsync(service).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
        {
            _logger.LogDebug("[SELFCHECK] {Service}: cancelled by shutdown", service.Name);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SELFCHECK] {Service}: unexpected error", service.Name);
        }
        finally
        {
            lock (_gate)
                _running.Remove(service.Name);
        }
    }

    private async Task CheckInternalAsync(TorServiceSettings service)
    {
        var target = $"{service.LocalAddress}:{service.LocalPort}";
        var sw = Stopwatch.StartNew();
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(service.LocalAddress, service.LocalPort, cts.Token).ConfigureAwait(false);
            sw.Stop();
            _logger.LogInformation(
                "[SELFCHECK] {Service}: INTERNAL OK target={Target} elapsed={ElapsedMs}ms",
                service.Name,
                target,
                sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (!_shutdownCts.IsCancellationRequested)
        {
            sw.Stop();
            _logger.LogWarning(
                "[SELFCHECK] {Service}: INTERNAL FAIL target={Target} elapsed={ElapsedMs}ms error={Error}",
                service.Name,
                target,
                sw.ElapsedMilliseconds,
                Describe(ex));
        }
    }

    private async Task CheckExternalAsync(TorServiceSettings service)
    {
        var check = service.SelfCheck ?? new ServiceSelfCheckSettings();
        var onion = OnionAddressReader.Get(_torPath);
        if (string.IsNullOrWhiteSpace(onion))
        {
            if (_onionWarningDone.Add(service.Name))
                _logger.LogWarning("[SELFCHECK] {Service}: EXTERNAL SKIP - onion address not available yet", service.Name);
            return;
        }

        var mode = NormalizeMode(check.Mode);
        var timeout = ExternalTimeout(check);
        var maxAttempts = Math.Clamp(check.Retries + 1, 1, 10);
        var url = $"http://{onion}:{service.HiddenServicePort}/";
        var target = $"{onion}:{service.HiddenServicePort}";

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (_shutdownCts.IsCancellationRequested)
                return;

            var stage = "start";
            var sw = Stopwatch.StartNew();
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
                cts.CancelAfter(timeout);

                if (mode == "tcp")
                {
                    stage = "SOCKS5 CONNECT";
                    await SocksConnectAsync(onion, service.HiddenServicePort, cts.Token).ConfigureAwait(false);
                    sw.Stop();
                    _logger.LogInformation(
                        "[SELFCHECK] {Service}: EXTERNAL OK (mode=tcp, attempt={Attempt}/{MaxAttempts}) target={Target} elapsed={ElapsedMs}ms",
                        service.Name,
                        attempt,
                        maxAttempts,
                        target,
                        sw.ElapsedMilliseconds);
                }
                else
                {
                    stage = "SOCKS5 CONNECT + HTTP GET";
                    using var response = await _torClient.GetAsync(
                        url,
                        HttpCompletionOption.ResponseHeadersRead,
                        cts.Token).ConfigureAwait(false);

                    stage = "reading response body";
                    var body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false) ?? string.Empty;
                    sw.Stop();

                    _logger.LogInformation(
                        "[SELFCHECK] {Service}: EXTERNAL OK (mode=http, attempt={Attempt}/{MaxAttempts}) url={Url} status={Status} elapsed={ElapsedMs}ms body={Preview}",
                        service.Name,
                        attempt,
                        maxAttempts,
                        url,
                        (int)response.StatusCode,
                        sw.ElapsedMilliseconds,
                        Preview(body));
                }
                return;
            }
            catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (!_shutdownCts.IsCancellationRequested)
            {
                sw.Stop();
                var detail = ex is OperationCanceledException
                    ? $"timeout after {timeout.TotalSeconds:0}s at stage \"{stage}\""
                    : Describe(ex);

                if (attempt >= maxAttempts)
                {
                    _logger.LogWarning(
                        "[SELFCHECK] {Service}: EXTERNAL FAIL (mode={Mode}, attempts={MaxAttempts}) target={Target} url={Url} elapsed={ElapsedMs}ms stage={Stage} error={Error}{Hint}",
                        service.Name,
                        mode,
                        maxAttempts,
                        target,
                        url,
                        sw.ElapsedMilliseconds,
                        stage,
                        detail,
                        GetSocksHint(detail));
                }
                else
                {
                    _logger.LogDebug(
                        "[SELFCHECK] {Service}: EXTERNAL attempt {Attempt}/{MaxAttempts} failed at stage={Stage} after {ElapsedMs}ms: {Error}; retrying",
                        service.Name,
                        attempt,
                        maxAttempts,
                        stage,
                        sw.ElapsedMilliseconds,
                        detail);
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(Math.Min(5, attempt)), _shutdownCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
            }
        }
    }

    /// <summary>
    /// "ТCP-режим" внешней проверки: SOCKS5 CONNECT к own .onion без HTTP-запроса.
    /// Подходит для SSH и других не-HTTP сервисов.
    /// </summary>
    private static async Task SocksConnectAsync(string host, int port, CancellationToken token)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(SocksHost, SocksPort, token).ConfigureAwait(false);
        using var stream = client.GetStream();

        await stream.WriteAsync(new byte[] { 5, 1, 0 }.AsMemory(), token).ConfigureAwait(false);
        var method = new byte[2];
        await stream.ReadExactlyAsync(method, token).ConfigureAwait(false);
        if (method[0] != 5 || method[1] != 0)
            throw new IOException($"SOCKS5 method negotiation failed: VER={method[0]}, METHOD={method[1]}");

        var hostBytes = Encoding.ASCII.GetBytes(host);
        if (hostBytes.Length > 255)
            throw new IOException("SOCKS5 hostname is too long");

        using var request = new MemoryStream();
        request.WriteByte(5); // VER
        request.WriteByte(1); // CMD = CONNECT
        request.WriteByte(0); // RSV
        request.WriteByte(3); // ATYP = DOMAINNAME (remote DNS on Tor side)
        request.WriteByte((byte)hostBytes.Length);
        request.Write(hostBytes);
        request.WriteByte((byte)(port >> 8));
        request.WriteByte((byte)(port & 0xFF));

        await stream.WriteAsync(request.ToArray().AsMemory(), token).ConfigureAwait(false);

        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        if (header[1] != 0)
            throw new IOException($"SOCKS5 CONNECT reply=0x{header[1]:X2}{SocksHint(header[1])}");

        var addressLength = header[3] switch
        {
            1 => 4,
            4 => 16,
            3 => -1,
            _ => throw new IOException($"SOCKS5 unexpected ATYP=0x{header[3]:X2}")
        };

        if (addressLength == -1)
        {
            var len = new byte[1];
            await stream.ReadExactlyAsync(len, token).ConfigureAwait(false);
            addressLength = len[0];
        }

        var tail = new byte[addressLength + 2];
        await stream.ReadExactlyAsync(tail, token).ConfigureAwait(false);
    }

    public void Stop()
    {
        _shutdownCts.Cancel();
        lock (_gate)
        {
            foreach (var t in _timers.Values)
                t.Dispose();
            _timers.Clear();
            _running.Clear();
        }
        _torClient.Dispose();
    }

    public void Dispose() => Stop();

    private static string NormalizeMode(string? mode)
        => string.Equals(mode, "tcp", StringComparison.OrdinalIgnoreCase) ? "tcp" : "http";

    private static TimeSpan ExternalTimeout(ServiceSelfCheckSettings check)
    {
        var seconds = check.TimeoutSeconds > 0 ? check.TimeoutSeconds : 120;
        return TimeSpan.FromSeconds(Math.Clamp(seconds, 10, 600));
    }

    private static string Describe(Exception exception, int maxLength = 600)
    {
        var parts = new List<string>();
        for (Exception? current = exception; current is not null && parts.Count < 4; current = current.InnerException)
            parts.Add($"{current.GetType().Name}: {current.Message}");

        var text = string.Join(" <- ", parts)
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Trim();
        return text.Length <= maxLength ? text : text[..maxLength] + "...";
    }

    private static string Preview(string body)
    {
        var text = body.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length <= 200 ? text : text[..200] + "...";
    }

    private static string SocksHint(byte reply) => reply switch
    {
        0x01 => " (general failure; Tor could not reach the destination)",
        0x02 => " (connection not allowed by Tor)",
        0x03 => " (network unreachable)",
        0x04 => " (host unreachable)",
        0x05 => " (connection refused by destination)",
        0x06 => " (TTL expired / circuit timeout; transient)",
        0x07 => " (command not supported)",
        0x08 => " (address type not supported)",
        _ => string.Empty
    };

    private static string GetSocksHint(string text)
    {
        var index = text.IndexOf("0x", StringComparison.OrdinalIgnoreCase);
        if (index < 0 || index + 4 > text.Length ||
            !byte.TryParse(text.AsSpan(index + 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var reply))
            return string.Empty;
        return SocksHint(reply);
    }
}
