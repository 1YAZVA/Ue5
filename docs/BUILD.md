# Сборка и публикация 0.1.0

## Требования

- Windows 10/11 x64 для запуска WPF.
- .NET 8 SDK для сборки из исходников.
- Запуск опубликованного ZIP не требует отдельно установленного .NET Runtime (self-contained).
- Python и Node.js не нужны.

## Локальная сборка (Windows)

```powershell
dotnet restore GIG.AIBridge.sln
dotnet build GIG.AIBridge.sln -c Release
dotnet test GIG.AIBridge.sln -c Release
dotnet publish src/GIG.AIBridge.App/GIG.AIBridge.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o artifacts/publish
```

Каталог `artifacts/publish` содержит `GIG.AIBridge.App.exe` и обязательные файлы .NET/WPF runtime. Упакуйте его содержимое в ZIP.

## GitHub Actions

Workflow `.github/workflows/build.yml` запускается вручную через `workflow_dispatch`, на PR в `main` и push в `main`. Он использует Windows runner, .NET 8, выполняет restore/build/test, публикует self-contained `win-x64` и загружает ZIP как artifact `GIG-AI-Bridge-v0.1.0-win-x64` (retention 14 дней).

Workflow имеет `contents: read`; для PR не получает write permissions и не публикует Releases. Он не использует секреты. Реальный результат появится только после успешного запуска Actions на GitHub. В среде разработки .NET SDK не обнаружен, поэтому сборка локально не запускалась.
