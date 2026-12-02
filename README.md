# TorHost

TorHost is a lightweight Tor hidden-service proxy for services that are already
running on the local machine or network. It generates `torrc` from
`appsettings.json`, starts and stops `tor.exe`, publishes every configured
service through a Tor onion address, and periodically checks each service both
internally and externally.

Key features:

- hidden services generated from a single `appsettings.json`;
- self-contained Tor runtime with pluggable transports (Snowflake, obfs4, etc.);
- internal TCP checks and external HTTP/TCP self-checks through Tor SOCKS5;
- console and Windows service modes;
- no built-in SSH server, ASP.NET Core web host, `HttpListener`, or command
  server — TorHost only exposes services that are already running.

## Configuration

Services are defined in `appsettings.json`:

```json
{
  "TorHost": {
    "Services": [
      {
        "Name": "WebApp1",
        "Enabled": true,
        "HiddenServicePort": 80,
        "LocalPort": 8080,
        "LocalAddress": "127.0.0.1",
        "SelfCheck": {
          "Enabled": true,
          "IntervalSeconds": 60,
          "TimeoutSeconds": 120,
          "Retries": 2,
          "Mode": "http"
        }
      }
    ]
  }
}
```

`LocalAddress` can be either `127.0.0.1` or the address of a remote service on
the network.

`SelfCheck` options:

- `IntervalSeconds` — check interval (default 60);
- `TimeoutSeconds` — timeout of a single external check through Tor (default 120);
- `Retries` — number of additional attempts on transient SOCKS errors (default 2);
- `Mode` — `http` (default) or `tcp` for non-HTTP services (SSH, etc.).

A `HiddenServicePort` line is generated for every service:

```text
HiddenServicePort <HiddenServicePort> <LocalAddress>:<LocalPort>
```

## Self-check

For every service with `SelfCheck.Enabled = true`:

- **INTERNAL** — a direct TCP connection to `<LocalAddress>:<LocalPort>`;
- **EXTERNAL** — through the Tor SOCKS proxy (`127.0.0.1:9050`):
  - `Mode: "http"` — HTTP GET to `http://<onion>:<HiddenServicePort>/`;
  - `Mode: "tcp"` — SOCKS5 CONNECT only to `<onion>:<HiddenServicePort>`
    (for SSH and other non-HTTP services).

Results are written to the log with the `[SELFCHECK]` prefix.

Note: the external check **does not limit the SOCKS5 connection setup time**
(the former `ConnectTimeout = 15s` caused false FAILs because Tor takes longer
to build a circuit to a `.onion`). The overall timeout is set by
`SelfCheck.TimeoutSeconds`, and transient errors (`0x06`, etc.) are retried.

Self-checks are delayed until Tor emits the `HS_DESC UPLOADED` event: the first
external request is sent only after the hidden-service descriptor has been
published to the HSDirs. Otherwise a client connecting to its own `.onion`
hangs in `waiting for rendezvous desc` and reports a false FAIL while the
service is not yet reachable from outside. If the event does not arrive within
90 seconds (for example, the descriptor was already published during a previous
run), the checks start anyway.

## Running

- Console: `TorHost.exe`
- Install the Windows service: `TorHost.exe -i`
- Remove the Windows service: `TorHost.exe -r`

Windows service name: `TorHost`.

## Build

```powershell
dotnet restore TorHost.csproj
dotnet build TorHost.csproj --no-restore -c Release
```

Output: `bin/Release/net10.0/`.

---

# Русская документация

Лёгкий Tor hidden-service прокси для уже запущенных в системе сервисов.

`TorHost`:

- генерирует `torrc` из `appsettings.json`, запускает/останавливает `tor.exe`
  и проверяет каждый сервис изнутри и через Tor.

## Конфигурация

Сервисы задаются в `appsettings.json`:

```json
{
  "TorHost": {
    "Services": [
      {
        "Name": "WebApp1",
        "Enabled": true,
        "HiddenServicePort": 80,
        "LocalPort": 8080,
        "LocalAddress": "127.0.0.1",
        "SelfCheck": {
          "Enabled": true,
          "IntervalSeconds": 60,
          "TimeoutSeconds": 120,
          "Retries": 2,
          "Mode": "http"
        }
      }
    ]
  }
}
```

`LocalAddress` может быть как `127.0.0.1`, так и адресом внешнего сервиса в сети.

Параметры `SelfCheck`:

- `IntervalSeconds` — период проверки (по умолчанию 60);
- `TimeoutSeconds` — таймаут одной внешней проверки через Tor (по умолчанию 120);
- `Retries` — число дополнительных попыток при transient-ошибках SOCKS (по умолчанию 2);
- `Mode` — `http` (по умолчанию) или `tcp` для не-HTTP сервисов (SSH и т.п.).

Для каждого сервиса генерируется строка:

```text
HiddenServicePort <HiddenServicePort> <LocalAddress>:<LocalPort>
```

## Self-check

Для каждого сервиса с `SelfCheck.Enabled = true`:

- **INTERNAL** — TCP-подключение напрямую к `<LocalAddress>:<LocalPort>`;
- **EXTERNAL** — через SOCKS-прокси Tor (`127.0.0.1:9050`):
  - `Mode: "http"` — HTTP GET на `http://<onion>:<HiddenServicePort>/`;
  - `Mode: "tcp"` — только SOCKS5 CONNECT к `<onion>:<HiddenServicePort>`
    (для SSH и других не-HTTP сервисов).

Результаты пишутся в лог с префиксом `[SELFCHECK]`.

Важно: внешняя проверка **не ограничивает время установки SOCKS5-соединения**
(прежний `ConnectTimeout = 15s` давал ложный FAIL, потому что Tor строит цепочку
к `.onion` дольше). Общий таймаут задаётся `SelfCheck.TimeoutSeconds`, а при
transient-ошибках (`0x06` и т.п.) выполняются повторные попытки.

Старт self-check откладывается до события Tor `HS_DESC UPLOADED`: первый
внешний запрос уходит только после того, как descriptor скрытого сервиса
опубликован в HSDir. Иначе клиент к собственному `.onion` повисает в
`waiting for rendezvous desc` и получает ложный FAIL, хотя сервис ещё не успел
стать доступен снаружи. Если событие не пришло за 90 секунд (например, descriptor
уже был опубликован в прошлом запуске), проверки всё равно запускаются.

## Запуск

- Консоль: `TorHost.exe`
- Установить Windows-сервис: `TorHost.exe -i`
- Удалить Windows-сервис: `TorHost.exe -r`

Имя Windows-сервиса: `TorHost`.

## Сборка

```powershell
dotnet restore TorHost.csproj
dotnet build TorHost.csproj --no-restore -c Release
```

Готовый output: `bin/Release/net10.0/`.
