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

The Russian documentation follows below.

---

## Русская документация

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
