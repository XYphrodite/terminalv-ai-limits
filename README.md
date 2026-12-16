# terminalv.ai-limits

Пакет расширения TerminalV: лимиты и доступность AI-CLI в сайдбаре.

## Провайдеры

| id | Источник данных | Что показывает |
| --- | --- | --- |
| claude | `~/.claude.json` → `cachedUsageUtilization` | 5 часов / 7 дней, `resets_at` |
| kimi | `~/.kimi-code/statusline-tokens.json` → `official` | 5 часов / 7 дней |
| codex | `~/.codex/auth.json` | установлен / авторизован |
| grok | `grok agent stdio` (`_x.ai/billing`, `_x.ai/auth/info`), `auth.json`, `version.json` | 7 дней / месяц, подписка, аккаунт, версия |
| agy | `agy -p /usage --output-format json` (фоновый вызов) | 5 часов / 7 дней по группам моделей |
| mimo | `~/.mimocode\bin\mimo.exe` | установлен |
| muse | `~/bin/muse.bat` | установлен |

Сетевых запросов нет. Пути переопределяются через `setOverride` (`key`, `path`).

## Методы host

- `getState` — снимок
- `refresh` — принудительная проверка, событие `changed`
- `setInterval` `{seconds}` — период 30…3600 с (по умолчанию 300)
- `setOverride` `{key, path}` — свой путь к бинарю/конфигу

## Установка

```powershell
TerminalV add-extension https://github.com/XYphrodite/terminalv-ai-limits/releases/latest/download/terminalv.ai-limits.zip --replace
# или локальный zip
TerminalV add-extension .\terminalv.ai-limits.zip --replace
```

После первой установки TerminalV (0.9.5+) сам находит новые версии по полю `updateUrl` в `extension.json` — отдельные релизы терминала не нужны.

Либо вручную: распаковать в `%LOCALAPPDATA%\TerminalV\extensions\terminalv.ai-limits\` и включить в настройках.

## Сборка

Контракт `TerminalV.Extensibility` берётся из NuGet-пакета на GitHub Packages. Для восстановления нужен токен с правом `read:packages` в переменной окружения (см. `nuget.config`):

```powershell
$env:TERMINALV_PACKAGES_TOKEN = '<PAT с read:packages>'
dotnet build host/AiLimitsExtension.csproj -c Release
dotnet run --project tests/AiLimitsExtension.Tests -c Release
```

## Релиз

Поднимите `version` в `extension.json`, закоммитьте и запушьте тег `v<version>`. Workflow `release` проверит совпадение тега с версией, прогонит тесты и опубликует `terminalv.ai-limits.zip`, `.sha256` и `extensions.json` в релиз этого репозитория.
