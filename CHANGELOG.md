# История изменений

## 0.1.0 — начальный рабочий прототип (предварительная реализация)

- Добавлены solution Visual Studio и WPF/C# проекты App, Core, Mcp и Tests на .NET 8.
- Добавлен тёмный русскоязычный UI с главной, подключением, каталогом инструментов, страницей сцены, журналом и настройками.
- Добавлен MCP Streamable HTTP JSON-RPC клиент с JSON/SSE, initialize/initialized, session/protocol headers, проверкой request ID, тайм-аутом, запретом redirects и loopback-only endpoint.
- Добавлен allowlist метаинструментов и read-only сцены, а также отказ при непрочитанной схеме/обязательных неизвестных параметрах.
- Добавлены mock unit-тесты и Windows GitHub Actions workflow для self-contained `win-x64` ZIP artifact.
- Добавлены руководство пользователя, протокол, инструкции сборки и актуализированы основные документы.

**Не подтверждено на момент записи:** локальные .NET build/test и Actions run; подключение этого клиента к реальному серверу UE; поведение конкретной версии MCP tools/schema.
