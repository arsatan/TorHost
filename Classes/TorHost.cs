using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

public sealed class TorHost : IDisposable
{
    private readonly ILogger<TorHost> _logger;
    private readonly TorHostSettings _settings;
    private readonly ServiceSelfCheck _selfCheck;
    private readonly string _torPath;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly TaskCompletionSource<bool> _torBootstrapped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Process? _torProcess;
    private int _started;
    private int _stopped;

    public TorHost(TorHostSettings settings, ServiceSelfCheck selfCheck, ILogger<TorHost> logger)
    {
        _settings = settings;
        _selfCheck = selfCheck;
        _logger = logger;
        _torPath = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Tor"));
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            return;

        _logger.LogInformation("[TORHOST] Starting TorHost (Tor path: {TorPath})", _torPath);
        StartTor();
        _ = Task.Run(async () =>
        {
            await WaitForBootstrapAsync().ConfigureAwait(false);
            await WaitForHiddenServicePublishedAsync().ConfigureAwait(false);
            if (!_shutdownCts.IsCancellationRequested)
                _selfCheck.Start();
        }, CancellationToken.None);
    }

    public void Stop(string reason = "manual stop")
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
            return;

        _logger.LogInformation("[TORHOST] Stopping: {Reason}", reason);
        _shutdownCts.Cancel();
        StopTor(reason);
        _selfCheck.Stop();
        _logger.LogInformation("[TORHOST] Stopped: {Reason}", reason);
    }

    private async Task WaitForBootstrapAsync()
    {
        var timeout = DateTime.UtcNow.AddMinutes(5);
        while (!_shutdownCts.IsCancellationRequested && DateTime.UtcNow < timeout)
        {
            if (_torBootstrapped.Task.IsCompletedSuccessfully)
            {
                _logger.LogInformation("[TOR] Bootstrap completed");
                return;
            }

            var process = _torProcess;
            if (process is not null)
            {
                try
                {
                    if (process.HasExited)
                    {
                        _logger.LogWarning("[TOR] Process exited before bootstrap; self-checks still scheduled");
                        return;
                    }
                }
                catch { }
            }

            try
            {
                await Task.Delay(1000, _shutdownCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        _logger.LogWarning("[TOR] Bootstrap was not observed within timeout; self-checks still scheduled");
    }

    /// <summary>
    /// Ждёт, пока Tor не подтвердит публикацию descriptor'а скрытого сервиса.
    /// Без этого первый внешний self-check стартует слишком рано: клиентский
    /// коннект к своему же .onion повисает в состоянии "waiting for rendezvous
    /// desc" и через 120 секунд выдаёт ложный EXTERNAL FAIL, хотя сервис ещё
    /// просто не успел опубликоваться в HSDir.
    /// </summary>
    private async Task WaitForHiddenServicePublishedAsync()
    {
        var onion = OnionAddressReader.Get(_torPath);
        if (string.IsNullOrWhiteSpace(onion))
        {
            _logger.LogWarning("[TOR] Hidden service hostname not found; delaying self-checks by 45s");
            await DelayAsync(TimeSpan.FromSeconds(45)).ConfigureAwait(false);
            return;
        }

        // 90 секунд достаточно для публикации нового descriptor'а, но если
        // сервис уже был опубликован в прошлом запуске, события UPLOADED может
        // не быть вовсе — тогда просто запускаем проверки и даём им подтвердить
        // доступность снаружи.
        var timeout = TimeSpan.FromSeconds(90);
        var sw = Stopwatch.StartNew();

        while (!_shutdownCts.IsCancellationRequested && sw.Elapsed < timeout)
        {
            try
            {
                var cookiePath = Path.Combine(_torPath, "Data", "control_auth_cookie");
                if (!File.Exists(cookiePath))
                {
                    await DelayAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    continue;
                }

                var cookieBytes = await File.ReadAllBytesAsync(cookiePath, _shutdownCts.Token).ConfigureAwait(false);
                if (cookieBytes.Length == 0)
                {
                    await DelayAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    continue;
                }

                using var client = new TcpClient();
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
                connectCts.CancelAfter(TimeSpan.FromSeconds(5));
                await client.ConnectAsync(IPAddress.Loopback, 9051, connectCts.Token).ConfigureAwait(false);

                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                using var writer = new StreamWriter(stream, Encoding.ASCII)
                {
                    AutoFlush = true,
                    NewLine = "\r\n"
                };

                await writer.WriteLineAsync($"AUTHENTICATE {Convert.ToHexString(cookieBytes)}")
                    .WaitAsync(connectCts.Token).ConfigureAwait(false);
                var auth = await reader.ReadLineAsync().WaitAsync(connectCts.Token).ConfigureAwait(false);
                if (auth is null || !auth.StartsWith("250", StringComparison.Ordinal))
                {
                    _logger.LogDebug("[TOR-CONTROL] Readiness authentication failed: {Reply}", auth ?? "<null>");
                    await DelayAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    continue;
                }

                await writer.WriteLineAsync("SETEVENTS HS_DESC")
                    .WaitAsync(connectCts.Token).ConfigureAwait(false);

                string? reply;
                do
                {
                    reply = await reader.ReadLineAsync().WaitAsync(connectCts.Token).ConfigureAwait(false);
                    if (reply is null)
                        throw new IOException("Tor control connection closed while subscribing to HS_DESC");
                }
                while (!reply.StartsWith("250", StringComparison.Ordinal));

                _logger.LogInformation("[TOR] Waiting for hidden service descriptor upload: {Onion}", onion);

                // После 100% bootstrap descriptor обычно создаётся и загружается
                // за 15-40 секунд. Ждём событие UPLOADED, а не фиксированную паузу.
                using var eventCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
                eventCts.CancelAfter(timeout);

                while (!eventCts.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync().WaitAsync(eventCts.Token).ConfigureAwait(false);
                    if (line is null)
                        break;

                    if (line.StartsWith("650 HS_DESC UPLOADED ", StringComparison.Ordinal)
                        && line.Contains(onion, StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogInformation(
                            "[TOR] Hidden service descriptor uploaded; starting self-checks in 5s ({Onion})",
                            onion);
                        await DelayAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        return;
                    }
                }
            }
            catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                // Таймаут отдельного control-подключения; повторим попытку.
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[TOR-CONTROL] Hidden service readiness wait failed");
            }

            if (sw.Elapsed >= timeout)
                break;

            await DelayAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }

        if (_shutdownCts.IsCancellationRequested)
            return;

        _logger.LogInformation(
            "[TOR] Hidden service upload event was not observed within {Timeout}; assuming the descriptor is already published and starting self-checks",
            timeout);
    }

    private async Task DelayAsync(TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, _shutdownCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // штатная остановка
        }
    }

    public void StartTor()
    {
        try
        {
            if (_shutdownCts.IsCancellationRequested)
                return;

            var existing = _torProcess;
            if (existing is not null)
            {
                try
                {
                    if (!existing.HasExited)
                    {
                        _logger.LogWarning("[TOR] Already running, PID {Pid}", existing.Id);
                        return;
                    }
                }
                catch { }
            }

            Directory.CreateDirectory(_torPath);
            var torExe = Path.Combine(_torPath, "tor.exe");
            if (!File.Exists(torExe))
            {
                _logger.LogError("[TOR] tor.exe not found: {Path}", torExe);
                return;
            }

            GenerateTorConfig();

            var startInfo = new ProcessStartInfo
            {
                FileName = torExe,
                Arguments = "-f torrc",
                WorkingDirectory = _torPath,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, args) =>
            {
                if (string.IsNullOrWhiteSpace(args.Data))
                    return;
                _logger.LogInformation("[TOR:stdout] {Line}", args.Data);
                if (args.Data.Contains("Bootstrapped 100%", StringComparison.OrdinalIgnoreCase))
                    _torBootstrapped.TrySetResult(true);
            };
            process.ErrorDataReceived += (_, args) =>
            {
                if (!string.IsNullOrWhiteSpace(args.Data))
                    _logger.LogWarning("[TOR:stderr] {Line}", args.Data);
            };
            process.Exited += (_, _) =>
            {
                _logger.LogWarning("[TOR] Process exited, code {ExitCode}", SafeExitCode(process));
            };

            _logger.LogInformation("[TOR] Starting {Exe} {Args} in {WorkingDir}", torExe, startInfo.Arguments, _torPath);
            if (!process.Start())
            {
                _logger.LogError("[TOR] Process.Start() returned false");
                process.Dispose();
                return;
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _torProcess = process;
            _logger.LogInformation("[TOR] Started PID {Pid}", process.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[TOR] Failed to start Tor");
        }
    }

    public void GenerateTorConfig()
    {
        try
        {
            var templatePath = Path.Combine(_torPath, "torrc.template");
            if (!File.Exists(templatePath))
            {
                _logger.LogError("[TOR-CONFIG] Template not found: {Path}", templatePath);
                return;
            }

            var enabled = _settings.Services.Where(s => s.Enabled).ToArray();
            var lines = enabled.Select(s =>
            {
                var addr = string.IsNullOrWhiteSpace(s.LocalAddress) ? "127.0.0.1" : s.LocalAddress.Trim();
                return $"HiddenServicePort {s.HiddenServicePort} {addr}:{s.LocalPort} # {s.Name}";
            });

            var block = enabled.Length == 0 ? "# No enabled services" : string.Join(Environment.NewLine, lines);
            var content = "#### DO NOT EDIT THIS FILE. Edit torrc.template instead.\r\n"
                + File.ReadAllText(templatePath)
                    .Replace("{HiddenServicePorts}", block);

            var configPath = Path.Combine(_torPath, "torrc");
            File.WriteAllText(configPath, content);
            _logger.LogInformation(
                "[TOR-CONFIG] Generated {ConfigPath}: {Services}",
                configPath,
                string.Join(", ", enabled.Select(s => $"{s.Name}:{s.HiddenServicePort}->{s.LocalAddress}:{s.LocalPort}")));

            foreach (var line in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith('#'))
                    continue;
                _logger.LogDebug("[TOR-CONFIG] {Line}", trimmed);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[TOR-CONFIG] Failed to generate config");
        }
    }

    public void StopTor(string reason = "shutdown")
    {
        var process = _torProcess;
        if (process is null)
            return;

        try
        {
            if (!process.HasExited)
            {
                var graceful = TryGracefulShutdownAsync().GetAwaiter().GetResult();
                _logger.LogInformation("[TOR] Control shutdown: {Result}", graceful ? "accepted" : "fallback to kill");
                if (!process.WaitForExit(5000))
                {
                    _logger.LogWarning("[TOR] Killing PID {Pid} with process tree", SafePid(process));
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(1500);
                }
            }
            _logger.LogInformation("[TOR] Stopped PID {Pid} ({Reason})", SafePid(process), reason);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[TOR] Error stopping Tor; forcing kill");
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(1000);
                }
            }
            catch { }
        }
        finally
        {
            process.Dispose();
            if (ReferenceEquals(_torProcess, process))
                _torProcess = null;
        }
    }

    private async Task<bool> TryGracefulShutdownAsync()
    {
        var cookiePath = Path.Combine(_torPath, "Data", "control_auth_cookie");
        if (!File.Exists(cookiePath))
            return false;

        // Cookie-файл Tor — это 32 бинарных байта. Control-протокол ждёт их
        // hex-представление. File.ReadAllText на бинарнике давал мусор,
        // поэтому AUTHENTICATE всегда падал и Tor приходилось убивать.
        var cookieBytes = await File.ReadAllBytesAsync(cookiePath).ConfigureAwait(false);
        if (cookieBytes.Length == 0)
            return false;
        var cookieHex = Convert.ToHexString(cookieBytes);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, 9051, cts.Token).ConfigureAwait(false);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            using var writer = new StreamWriter(stream, Encoding.ASCII)
            {
                AutoFlush = true,
                NewLine = "\r\n"
            };

            // У Tor нет приветственного баннера: первым пишет клиент.
            await writer.WriteLineAsync($"AUTHENTICATE {cookieHex}").WaitAsync(cts.Token).ConfigureAwait(false);
            var auth = await reader.ReadLineAsync().WaitAsync(cts.Token).ConfigureAwait(false);
            if (auth is null || !auth.StartsWith("250", StringComparison.Ordinal))
            {
                _logger.LogDebug("[TOR-CONTROL] Authentication failed: {Reply}", auth ?? "<null>");
                return false;
            }

            await writer.WriteLineAsync("SIGNAL SHUTDOWN").WaitAsync(cts.Token).ConfigureAwait(false);
            var shutdown = await reader.ReadLineAsync().WaitAsync(cts.Token).ConfigureAwait(false);
            return shutdown is not null && shutdown.StartsWith("250", StringComparison.Ordinal);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[TOR-CONTROL] Graceful shutdown attempt failed");
            return false;
        }
    }

    private static int SafePid(Process process)
    {
        try { return process.Id; }
        catch { return -1; }
    }

    private static int SafeExitCode(Process process)
    {
        try { return process.ExitCode; }
        catch { return -1; }
    }

    public void Dispose() => Stop("dispose");
}
