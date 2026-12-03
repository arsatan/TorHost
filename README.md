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

## Using the Tor SOCKS proxy

TorHost does not include an SSH server, but the Tor instance it runs exposes a
SOCKS5 proxy on `127.0.0.1:9050`. Local clients can use it to reach external
services, including other hidden services. For example, to connect to an SSH
server published as a `.onion` address, put the following into `sshconnect.bat`
(replace the placeholders with your own paths and values):

```bat
ssh -v -i <path_to_idrsa>\id_rsa  -o "ProxyCommand=<path_to_ncat>/ncat.exe -v --proxy 127.0.0.1:9050 --proxy-type socks5 --proxy-dns remote %%h %%p"  -o "StrictHostKeyChecking=accept-new" <ssh_username>@<onion_address>.onion
```

`ncat` acts here as a bridge between SSH and SOCKS5, and `--proxy-dns remote`
makes Tor resolve the `.onion` address. `%%h` and `%%p` are the host and port
passed by OpenSSH to `ProxyCommand`, written with doubled percent signs for a
`.bat` file.

If key-based authentication fails and the remote SSH server allows password
authentication, you will see the usual password prompt. Tor only carries the
connection; it does not replace SSH authentication.

## Updating the Tor runtime

`Tor/torrc.template` contains the base Tor configuration. TorHost only replaces
the `{HiddenServicePorts}` placeholder with lines generated from
`appsettings.json` and writes the result to `Tor/torrc` at startup. Do not edit
the generated `torrc` — it is recreated on every start.

To update Tor, you can take a `torrc` from a current Tor Browser build (or
another official distribution) and use it as the new template. Keep or add the
`{HiddenServicePorts}` placeholder on its own line — without it no hidden
service ports will be published. Also keep the settings TorHost relies on:

- `SocksPort 9050` — the proxy used by external self-checks;
- `ControlPort 9051` and `CookieAuthentication 1` — used to wait for the
  `HS_DESC UPLOADED` event and for graceful shutdown;
- `HiddenServiceDir hidden_service` — the hidden-service directory;
- `DataDirectory .\Data` — Tor state and the control cookie;
- `GeoIPFile .\geoip` and `GeoIPv6File .\geoip6` — relative to the Tor
  directory; keep these paths in sync with the actual file locations.

`HiddenServiceDir` also determines where the onion address is stored. After the
first launch, Tor writes the generated address to the `hostname` file inside
that directory — `Tor/hidden_service/hostname` with the default template, where
`Tor` is the working directory of `tor.exe`. TorHost reads the address from
there. Keep this directory private: it contains the hidden-service keys and is
excluded by `.gitignore`. If you change `HiddenServiceDir` without moving the
existing directory, Tor will generate a new onion address.

`Tor/tor.exe`, `Tor/geoip`, `Tor/geoip6`, and the contents of
`Tor/PluggableTransports/` can also be replaced with files from the same Tor
Browser build. Keep the file names and directory layout: the template references
`PluggableTransports\lyrebird.exe` and `PluggableTransports\conjure-client.exe`.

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

## Использование SOCKS-прокси Tor

В составе TorHost нет SSH-сервера, но запущенный им Tor поднимает SOCKS5-прокси
`127.0.0.1:9050`. Через него локальные клиенты могут подключаться к внешним
сервисам, в том числе к другим скрытым сервисам. Например, чтобы подключиться
по SSH к серверу с `.onion`-адресом, создайте `sshconnect.bat` (замените
заглушки на свои пути и значения):

```bat
ssh -v -i <path_to_idrsa>\id_rsa  -o "ProxyCommand=<path_to_ncat>/ncat.exe -v --proxy 127.0.0.1:9050 --proxy-type socks5 --proxy-dns remote %%h %%p"  -o "StrictHostKeyChecking=accept-new" <ssh_username>@<onion_address>.onion
```

`ncat` здесь работает как мост между SSH и SOCKS5, а `--proxy-dns remote`
заставляет разрешать `.onion`-адрес через прокси. `%%h` и `%%p` — хост и порт,
которые OpenSSH передаёт в `ProxyCommand`; в `.bat`-файле знаки `%` удваиваются.

Если авторизация по ключу не пройдёт, а на удалённом SSH-сервере разрешён вход
по логину и паролю, вы увидите обычное приглашение ввода пароля. Tor лишь
проводит соединение и не заменяет аутентификацию SSH.

## Обновление Tor

`Tor/torrc.template` содержит базовую конфигурацию Tor. TorHost лишь заменяет
заглушку `{HiddenServicePorts}` на строки, сгенерированные из
`appsettings.json`, и при старте записывает результат в `Tor/torrc`. Не
редактируйте сгенерированный `torrc` — он пересоздаётся при каждом запуске.

Для обновления Tor можно взять `torrc` из актуальной сборки Tor Browser (или
другого официального дистрибутива) и использовать его как новый шаблон.
Обязательно сохраните (или добавьте) заглушку `{HiddenServicePorts}` отдельной
строкой — без неё порты скрытых сервисов не будут опубликованы. Также сохраните
настройки, на которые рассчитывает TorHost:

- `SocksPort 9050` — прокси для внешних self-check;
- `ControlPort 9051` и `CookieAuthentication 1` — ожидание события
  `HS_DESC UPLOADED` и корректная остановка;
- `HiddenServiceDir hidden_service` — каталог скрытого сервиса;
- `DataDirectory .\Data` — состояние Tor и control-cookie;
- `GeoIPFile .\geoip` и `GeoIPv6File .\geoip6` — пути относительно каталога
  Tor; держите их в соответствии с фактическим расположением файлов.

`HiddenServiceDir` также определяет, где хранится onion-адрес. После первого
запуска Tor записывает сгенерированный адрес в файл `hostname` внутри этого
каталога — при настройке по умолчанию это `Tor/hidden_service/hostname`, где
`Tor` — рабочий каталог `tor.exe`. TorHost читает адрес оттуда. Держите этот
каталог закрытым: в нём лежат ключи скрытого сервиса, и он исключён в
`.gitignore`. Если изменить `HiddenServiceDir`, не перенеся существующий
каталог, Tor сгенерирует новый onion-адрес.

`Tor/tor.exe`, `Tor/geoip`, `Tor/geoip6` и содержимое
`Tor/PluggableTransports/` также можно заменить файлами из той же сборки Tor
Browser. Сохраняйте имена файлов и структуру каталогов: шаблон ссылается на
`PluggableTransports\lyrebird.exe` и `PluggableTransports\conjure-client.exe`.

## Сборка

```powershell
dotnet restore TorHost.csproj
dotnet build TorHost.csproj --no-restore -c Release
```

Готовый output: `bin/Release/net10.0/`.
