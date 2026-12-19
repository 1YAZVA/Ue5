# История изменений

## 0.1.0 — начальный рабочий прототип (предварительная реализация)

- Добавлены solution Visual Studio и WPF/C# проекты App, Core, Mcp и Tests на .NET 8.
- Добавлен тёмный русскоязычный UI с главной, подключением, каталогом инструментов, страницей сцены, журналом и настройками.
- Добавлен MCP Streamable HTTP JSON-RPC клиент с JSON/SSE, initialize/initialized, session/protocol headers, проверкой request ID, тайм-аутом, запретом redirects и loopback-only endpoint.
- Добавлен allowlist метаинструментов и read-only сцены, а также отказ при непрочитанной схеме/обязательных неизвестных параметрах.
- Добавлены mock unit-тесты и Windows GitHub Actions workflow для self-contained `win-x64` ZIP artifact.
- Добавлены руководство пользователя, протокол, инструкции сборки и актуализированы основные документы.

**Подтверждено:** после отчёта пользователя о Windows crash (BEX64 в USER32.dll) исправлен DPI manifest: legacy `dpiAware` теперь использует `true/pm`, а `PerMonitorV2` задан через `dpiAwareness`. Добавлены логирование управляемых ошибок старта и smoke-проверка WPF-процесса. GitHub Actions run [50486635832](https://github.com/1YAZVA/Ue5/actions/runs/50486635832) успешно выполнил сборку, 12 unit-тестов, запуск smoke-проверки, self-contained публикацию и загрузку ZIP. Это подтверждает запуск на GitHub Windows runner, но не гарантирует исправление на конкретном ПК Windows 10. Подключение к реальному UE/MCP не проверялось.
