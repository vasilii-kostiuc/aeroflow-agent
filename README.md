# aeroflow-agent

Локальный аудио-агент AeroFlow: исполняет команды воспроизведения от
`aeroflow-playback` и сообщает результат. Не содержит бизнес-логику аэропорта —
видит только `jobId` и нейтральную аудиопоследовательность (задача 016).

```text
agent_commands (RabbitMQ) -> PlaySequenceCommand
  -> download/кэш файлов по audioAssetId (эндпоинт aeroflow-core)
  -> последовательное воспроизведение (системный плеер)
  -> agent_events: audio.playback_started / _completed / _failed
```

## Стек

C# / .NET Worker Service. Агент рассчитан на on-prem машину у аудиовыхода
(Windows или Linux). Выпускается архивами с self-contained бинарником, которому
не нужен установленный .NET (см. «Установка»).

## Запуск

```bash
dotnet run --project src/AeroFlow.Agent
```

Конфигурация — `appsettings.json`, секция `Agent`. Поверх него читается
`appsettings.{окружение}.json` (`Development` при `dotnet run`, иначе
`Production`), а поверх файлов — переменные окружения с префиксом `AGENT_`
(формат .NET: `AGENT_Agent__Simulate=true`). Файлы конфигурации читаются из
папки агента, а не из текущего каталога; при `dotnet run` это папка сборки, куда
они копируются. Относительный `CacheDir` по-прежнему считается от текущего
каталога, поэтому установленному агенту задают абсолютный путь.

| Ключ | Назначение | По умолчанию |
| --- | --- | --- |
| `AmqpUri` | RabbitMQ (тот же брокер, что у core/playback); `amqps://` — с TLS | `amqp://guest:guest@localhost:5672/` |
| `BrokerCaCertPath` | `ca.crt` частного CA брокера: цепочка проверяется только по нему; пусто — системное хранилище. Имя сервера проверяется всегда | пусто |
| `CommandsQueue` / `EventsQueue` | очереди команд и статусов | `agent_commands` / `agent_events` |
| `CoreBaseUrl` | базовый URL core для скачивания аудио | `http://localhost:8080/` |
| `CoreToken` | токен агента для скачивания (`AGENT_TOKEN` core), заголовок `Authorization: Bearer` | пусто; в `appsettings.Development.json` — `dev-agent-token` |
| `CacheDir` | локальный кэш файлов и маркеры дедупликации | `var/cache` |
| `PlayerCommand` | команда плеера, `{file}` — путь к файлу; часть с пробелами — в кавычках `"…"` или `'…'` | `ffplay -nodisp -autoexit -loglevel error {file}` |
| `MaxCommandAgeSeconds` | команды старше порога не играются, а фейлятся как `stale command` (защита от бэклога durable-очереди, пока агент был выключен) | `300` |
| `Simulate` | режим без звука: лог + пауза (docker/CI) | `false` |

## Подключение к серверу

Агент за NAT подключается к серверу сам (задача 038): `amqps` на 5671 под
пользователем брокера `aeroflow-agent` и `https` к `/internal` core с токеном.
Настройки подключения, включая пароль и токен, лежат в
`appsettings.Production.json` в папке агента. Этого файла нет в git и в сборке,
поэтому обновление агента его не затирает. Значения и `ca.crt` — в
`deploy/README.md` корневого репозитория.

Если брокер недоступен при старте, агент повторяет подключение каждые 5 с;
разорванное соединение клиент восстанавливает сам. Итог воспроизведения
(`completed`/`failed`/`interrupted`) агент повторяет, пока брокер его не примет.

## Установка

Архивы — в GitHub Releases репозитория: `aeroflow-agent-<версия>-win-x64.zip`,
`-linux-x64.tar.gz` и `-linux-arm64.tar.gz` (например, Raspberry Pi). В архиве
один исполняемый файл и `appsettings.json`.

1. Распаковать архив в папку агента, например `C:\AeroFlow` или
   `/opt/aeroflow-agent`.
2. Положить рядом `appsettings.Production.json` и `ca.crt` (см. «Подключение к
   серверу») и задать в нём абсолютный `CacheDir`.
3. Поставить плеер: на Linux — пакет `ffmpeg`; на Windows — сборку ffmpeg в
   `PATH` или полный путь к `ffplay.exe` в `PlayerCommand`. В архив он не входит.
   Путь с пробелами берут в кавычки; в JSON это выглядит так:

   ```json
   "PlayerCommand": "'C:\\Program Files\\ffmpeg\\bin\\ffplay.exe' -nodisp -autoexit -loglevel error {file}"
   ```
4. Проверить установку: `AeroFlow.Agent check` (на Windows
   `AeroFlow.Agent.exe check`). Команда проверяет конфиг, `ca.crt`, брокер
   (TLS, логин, права), токен к core, кэш и плеер и печатает `[ OK ]`,
   `[FAIL]` или `[SKIP]` с подсказкой; код выхода 0 — ошибок нет. Она только
   читает, поэтому её можно запускать и рядом с работающим агентом.
   `check --sound` дополнительно проигрывает короткий тестовый сигнал: он
   проверяет аудиовыход, и в зале его будет слышно.
5. Запустить `AeroFlow.Agent.exe` или `./AeroFlow.Agent`, из любого каталога.

На Linux агенту нужны `libssl` и `ca-certificates`: без них не работают `amqps`
и `https`. На обычных дистрибутивах и в Raspberry Pi OS они уже стоят. Windows
предупредит о неподписанном `.exe` при первом запуске (SmartScreen).

Обновление — распаковать архив новой версии в ту же папку: бинарник и
`appsettings.json` заменятся, `appsettings.Production.json` и кэш останутся.
Службой (Windows Service, systemd) агент пока не устанавливается.

## Сборка и выпуск

```bash
dotnet publish src/AeroFlow.Agent -c Release -r win-x64 -o out/win-x64   # или linux-x64, linux-arm64
```

С RID публикация даёт один self-contained файл с вшитыми отладочными символами;
без RID (`dotnet run`, `dotnet test`, Docker-образ) сборка обычная. Выпуск —
тег `v*` (`git tag v0.1.0 && git push origin v0.1.0`): workflow `release`
прогоняет тесты, собирает архивы трёх платформ и создаёт GitHub Release с версией
из тега. Ручной запуск workflow с ветки только собирает архивы как артефакты.

## Тесты

```bash
dotnet test
```

## Ограничения первого среза

* нет `Stop/Pause/Resume/SetVolume` — придут с emergency mode;
* дедупликация повторной команды best-effort (без БД по architecture.md);
  строгая идемпотентность — выше, в playback;
* один агент, один audio output.
