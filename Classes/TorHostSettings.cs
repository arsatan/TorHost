public class TorHostSettings
{
    public List<TorServiceSettings> Services { get; set; } = [];
}

public class TorServiceSettings
{
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public int HiddenServicePort { get; set; }
    public int LocalPort { get; set; }
    public string LocalAddress { get; set; } = "127.0.0.1";
    public ServiceSelfCheckSettings SelfCheck { get; set; } = new();
}

public class ServiceSelfCheckSettings
{
    public bool Enabled { get; set; } = true;
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>
    /// Таймаут одной внешней проверки через Tor SOCKS. По умолчанию 120 секунд:
    /// построение цепочки к .onion через bridge/snowflake может занимать 30-60 секунд.
    /// </summary>
    public int TimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// Дополнительные попытки при transient-ошибках SOCKS (0x06 TTL expired и т.п.).
    /// </summary>
    public int Retries { get; set; } = 2;

    /// <summary>
    /// http (по умолчанию) — HTTP GET через SOCKS; tcp — только SOCKS5 CONNECT.
    /// </summary>
    public string Mode { get; set; } = "http";
}
