using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using GIG.AIBridge.Core;
using GIG.AIBridge.Mcp;
using Microsoft.Win32;

namespace GIG.AIBridge.App.ViewModels;

public sealed record JournalItem(string Time, string Type, string Message);

public sealed class MainViewModel : INotifyPropertyChanged, IDisposable
{
    private const string DefaultEndpoint = "http://127.0.0.1:8000/mcp";
    private McpService? _service;
    private string _selectedSection = "Главная";
    private string _endpoint = DefaultEndpoint;
    private string _connectionStatus = "Нет подключения";
    private string _mcpStatus = "Нет подключения";
    private string _serverName = "—";
    private string _projectName = "—";
    private string _engineVersion = "—";
    private string _currentLevel = "—";
    private string _toolsetCount = "—";
    private string _searchText = string.Empty;
    private string _sceneOutput = "Запросы сцены доступны только для чтения.";
    private string _toolOutput = "Выберите набор и загрузите его описание.";
    private string? _selectedToolName;
    private ToolsetInfo? _selectedToolset;
    private bool _busy;

    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<ToolsetInfo> Toolsets { get; } = [];
    public ObservableCollection<string> ToolNames { get; } = [];
    public ObservableCollection<JournalItem> Journal { get; } = [];
    public ICollectionView ToolsetsView { get; }

    public string Version => "0.1.0";
    public string Endpoint { get => _endpoint; set => Set(ref _endpoint, value); }
    public string SelectedSection { get => _selectedSection; set { if (Set(ref _selectedSection, value)) { OnPropertyChanged(nameof(PageTitle)); OnPropertyChanged(nameof(IsHomeVisible)); OnPropertyChanged(nameof(IsConnectionVisible)); OnPropertyChanged(nameof(IsToolsVisible)); OnPropertyChanged(nameof(IsSceneVisible)); OnPropertyChanged(nameof(IsJournalVisible)); OnPropertyChanged(nameof(IsSettingsVisible)); } } }
    public string PageTitle => SelectedSection;
    public bool IsHomeVisible => SelectedSection == "Главная";
    public bool IsConnectionVisible => SelectedSection == "Подключение";
    public bool IsToolsVisible => SelectedSection == "Инструменты MCP";
    public bool IsSceneVisible => SelectedSection == "Сцена";
    public bool IsJournalVisible => SelectedSection == "Журнал";
    public bool IsSettingsVisible => SelectedSection == "Настройки";
    public string ConnectionStatus { get => _connectionStatus; private set => Set(ref _connectionStatus, value); }
    public string McpStatus { get => _mcpStatus; private set => Set(ref _mcpStatus, value); }
    public string ServerName { get => _serverName; private set => Set(ref _serverName, value); }
    public string ProjectName { get => _projectName; private set => Set(ref _projectName, value); }
    public string EngineVersion { get => _engineVersion; private set => Set(ref _engineVersion, value); }
    public string CurrentLevel { get => _currentLevel; private set => Set(ref _currentLevel, value); }
    public string ToolsetCount { get => _toolsetCount; private set => Set(ref _toolsetCount, value); }
    public string SearchText { get => _searchText; set { if (Set(ref _searchText, value)) ToolsetsView.Refresh(); } }
    public string SceneOutput { get => _sceneOutput; private set => Set(ref _sceneOutput, value); }
    public string ToolOutput { get => _toolOutput; private set => Set(ref _toolOutput, value); }
    public string? SelectedToolName { get => _selectedToolName; set { if (Set(ref _selectedToolName, value)) (DescribeToolCommand as AsyncCommand)?.RaiseCanExecuteChanged(); } }
    public ToolsetInfo? SelectedToolset { get => _selectedToolset; set { if (Set(ref _selectedToolset, value)) (DescribeToolsetCommand as AsyncCommand)?.RaiseCanExecuteChanged(); } }
    public bool IsBusy { get => _busy; private set { if (Set(ref _busy, value)) RefreshCommandStates(); } }

    public ICommand NavigateCommand { get; }
    public ICommand ConnectCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand RefreshToolsetsCommand { get; }
    public ICommand DescribeToolsetCommand { get; }
    public ICommand DescribeToolCommand { get; }
    public ICommand SceneLevelCommand { get; }
    public ICommand SceneFoldersCommand { get; }
    public ICommand SceneFindActorsCommand { get; }
    public ICommand CopySceneCommand { get; }
    public ICommand CopyToolCommand { get; }
    public ICommand CopyJournalCommand { get; }
    public ICommand ClearJournalCommand { get; }
    public ICommand ExportDiagnosticCommand { get; }
    public ICommand CopyDiagnosticCommand { get; }

    public MainViewModel()
    {
        ToolsetsView = CollectionViewSource.GetDefaultView(Toolsets);
        ToolsetsView.Filter = item => item is ToolsetInfo info &&
            (string.IsNullOrWhiteSpace(SearchText) || info.Name.Contains(SearchText, StringComparison.OrdinalIgnoreCase) || info.Description.Contains(SearchText, StringComparison.OrdinalIgnoreCase));
        NavigateCommand = new RelayCommand(value => SelectedSection = value?.ToString() ?? "Главная");
        ConnectCommand = new AsyncCommand(_ => ConnectAsync(), _ => !IsBusy);
        DisconnectCommand = new RelayCommand(_ => Disconnect());
        RefreshToolsetsCommand = new AsyncCommand(_ => RefreshToolsetsAsync(), _ => !IsBusy && _service is not null);
        DescribeToolsetCommand = new AsyncCommand(_ => DescribeSelectedToolsetAsync(), _ => !IsBusy && _service is not null && SelectedToolset is not null);
        DescribeToolCommand = new AsyncCommand(_ => DescribeSelectedToolAsync(), _ => !IsBusy && _service is not null && SelectedToolName is not null);
        SceneLevelCommand = new AsyncCommand(_ => RunSceneReadAsync("EditorToolset.LevelToolset.GetCurrentLevel"), _ => !IsBusy && _service is not null);
        SceneFoldersCommand = new AsyncCommand(_ => RunSceneReadAsync("EditorToolset.LevelToolset.GetFolders"), _ => !IsBusy && _service is not null);
        SceneFindActorsCommand = new AsyncCommand(_ => RunSceneReadAsync("EditorToolset.LevelToolset.FindActors"), _ => !IsBusy && _service is not null);
        CopySceneCommand = new RelayCommand(_ => CopyText(SceneOutput));
        CopyToolCommand = new RelayCommand(_ => CopyText(ToolOutput));
        CopyJournalCommand = new RelayCommand(_ => CopyText(BuildDiagnostic(includeJournal: true)));
        ClearJournalCommand = new RelayCommand(_ => Journal.Clear());
        ExportDiagnosticCommand = new RelayCommand(_ => ExportDiagnostic());
        CopyDiagnosticCommand = new RelayCommand(_ => CopyText(BuildDiagnostic(includeJournal: false)));
    }

    private async Task ConnectAsync()
    {
        IsBusy = true;
        Disconnect();
        try
        {
            if (!Uri.TryCreate(Endpoint.Trim(), UriKind.Absolute, out var uri)) throw new ArgumentException("Укажите корректный URL MCP.");
            var service = new McpService(uri);
            _service = service;
            ConnectionStatus = "Подключение…";
            McpStatus = "Инициализация MCP…";
            var info = await service.ConnectAsync();
            ServerName = info.ServerName;
            ProjectName = Display(info.ProjectName);
            EngineVersion = Display(info.EngineVersion);
            ConnectionStatus = "Подключено";
            McpStatus = $"Подключено · протокол {info.ProtocolVersion}";
            AddLog("Подключение", $"Успешная инициализация MCP-сервера {info.ServerName}; версия {info.ServerVersion}.");
            await RefreshToolsetsAsync();
        }
        catch (Exception ex)
        {
            _service?.Dispose(); _service = null;
            ConnectionStatus = "Нет подключения";
            McpStatus = "Ошибка подключения";
            ServerName = ProjectName = EngineVersion = "—";
            ToolsetCount = "—";
            Toolsets.Clear(); ToolNames.Clear();
            AddLog("Ошибка", FriendlyError(ex));
            SceneOutput = FriendlyError(ex);
        }
        finally { IsBusy = false; }
    }

    private void Disconnect()
    {
        if (_service is null) return;
        _service.Dispose(); _service = null;
        ConnectionStatus = "Нет подключения"; McpStatus = "Нет подключения";
        ServerName = ProjectName = EngineVersion = CurrentLevel = ToolsetCount = "—";
        Toolsets.Clear(); ToolNames.Clear();
        AddLog("Отключение", "Соединение с MCP закрыто.");
    }

    private async Task RefreshToolsetsAsync()
    {
        if (_service is null) return;
        IsBusy = true;
        try
        {
            var result = await _service.ListToolsetsAsync();
            var parsed = McpToolsetParser.Parse(McpContentReader.GetText(result));
            Toolsets.Clear();
            foreach (var item in parsed) Toolsets.Add(item);
            ToolsetCount = parsed.Count.ToString();
            if (parsed.Count == 0) ToolOutput = "Сервер ответил, но список наборов не удалось распознать. Сырой ответ:\n" + McpContentReader.GetText(result);
            AddLog("Запрос", $"Получен список наборов инструментов: {parsed.Count}.");
        }
        catch (Exception ex) { ToolOutput = FriendlyError(ex); AddLog("Ошибка", FriendlyError(ex)); }
        finally { IsBusy = false; }
    }

    private async Task DescribeSelectedToolsetAsync()
    {
        if (_service is null || SelectedToolset is null) return;
        IsBusy = true;
        try
        {
            var result = await _service.DescribeToolsetsAsync([SelectedToolset.Name]);
            ToolOutput = McpContentReader.GetText(result);
            ToolNames.Clear();
            foreach (var name in ExtractQualifiedNames(ToolOutput)) ToolNames.Add(name);
            AddLog("Запрос", $"Загружено описание набора {SelectedToolset.Name}.");
        }
        catch (Exception ex) { ToolOutput = FriendlyError(ex); AddLog("Ошибка", FriendlyError(ex)); }
        finally { IsBusy = false; }
    }

    private async Task DescribeSelectedToolAsync()
    {
        if (_service is null || SelectedToolName is null) return;
        IsBusy = true;
        try
        {
            var result = await _service.DescribeToolsAsync([SelectedToolName]);
            ToolOutput = McpContentReader.GetText(result);
            AddLog("Запрос", $"Загружена схема функции {SelectedToolName}.");
        }
        catch (Exception ex) { ToolOutput = FriendlyError(ex); AddLog("Ошибка", FriendlyError(ex)); }
        finally { IsBusy = false; }
    }

    private async Task RunSceneReadAsync(string method)
    {
        if (_service is null) return;
        IsBusy = true;
        try
        {
            var outcome = await _service.InvokeSceneReadAsync(method);
            SceneOutput = outcome.Message;
            if (outcome.Executed)
            {
                AddLog("Запрос сцены", $"{method}: {Limit(outcome.Message, 700)}");
                if (method.EndsWith("GetCurrentLevel", StringComparison.Ordinal)) CurrentLevel = ExtractLevel(outcome.Message);
            }
            else AddLog("Диагностика", outcome.Message);
        }
        catch (Exception ex) { SceneOutput = FriendlyError(ex); AddLog("Ошибка", FriendlyError(ex)); }
        finally { IsBusy = false; }
    }

    private void RefreshCommandStates()
    {
        foreach (var command in new[] { ConnectCommand, RefreshToolsetsCommand, DescribeToolsetCommand, DescribeToolCommand, SceneLevelCommand, SceneFoldersCommand, SceneFindActorsCommand })
            (command as AsyncCommand)?.RaiseCanExecuteChanged();
    }

    private void AddLog(string type, string message)
    {
        var clean = Redact(message);
        Journal.Insert(0, new JournalItem(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"), type, Limit(clean, 1200)));
        while (Journal.Count > 1000) Journal.RemoveAt(Journal.Count - 1);
    }

    private string BuildDiagnostic(bool includeJournal)
    {
        var lines = new List<string>
        {
            "GIG AI BRIDGE — диагностика",
            $"Версия приложения: {Version}",
            $"Время: {DateTimeOffset.Now:O}",
            $"Состояние: {ConnectionStatus}",
            $"Состояние MCP: {McpStatus}",
            $"Endpoint: {SafeEndpoint(Endpoint)}",
            $"Сервер: {ServerName}",
            $"Проект: {ProjectName}",
            $"Версия Unreal Engine: {EngineVersion}",
            $"Число наборов инструментов: {ToolsetCount}",
            "Идентификатор MCP-сеанса и пути каталогов намеренно не экспортируются."
        };
        if (includeJournal)
        {
            lines.Add("\n--- Журнал ---");
            lines.AddRange(Journal.Reverse().Select(x => Redact($"[{x.Time}] [{x.Type}] {x.Message}")));
        }
        return string.Join(Environment.NewLine, lines);
    }

    private void ExportDiagnostic()
    {
        var dialog = new SaveFileDialog { Filter = "Текстовый файл (*.txt)|*.txt", FileName = "gig-ai-bridge-diagnostic.txt", DefaultExt = ".txt" };
        if (dialog.ShowDialog() != true) return;
        try { File.WriteAllText(dialog.FileName, BuildDiagnostic(includeJournal: true)); AddLog("Экспорт", "Диагностика сохранена в TXT."); }
        catch (Exception ex) { AddLog("Ошибка", $"Не удалось сохранить диагностику: {ex.Message}"); }
    }

    private static IEnumerable<string> ExtractQualifiedNames(string text)
    {
        foreach (Match match in Regex.Matches(text, @"\b[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*){2,}\b"))
            yield return match.Value;
    }

    private static string ExtractLevel(string text)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
                foreach (var p in doc.RootElement.EnumerateObject())
                    if (p.Name.Contains("level", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == System.Text.Json.JsonValueKind.String) return p.Value.GetString() ?? "—";
        }
        catch { }
        return "—";
    }

    private static string SafeEndpoint(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return "[некорректный адрес скрыт]";
        var host = uri.HostNameType == UriHostNameType.IPv6 ? $"[{uri.DnsSafeHost.Trim('[', ']')}]" : uri.DnsSafeHost;
        return $"{uri.Scheme}://{host}:{uri.Port}/…";
    }

    private static string Redact(string text)
    {
        text = Regex.Replace(text, @"(?i)(Mcp-Session-Id|session[_ -]?id)\s*[:=]\s*\S+", "$1=[СКРЫТО]");
        text = Regex.Replace(text, "\\b[A-Z]:\\\\[^\\r\\n\\\"']+", "[ЛОКАЛЬНЫЙ ПУТЬ СКРЫТ]");
        return text;
    }

    private static string FriendlyError(Exception ex) => ex switch
    {
        UnauthorizedAccessException => ex.Message,
        OperationCanceledException => "Операция отменена или истёк тайм-аут запроса.",
        HttpRequestException => $"Не удалось связаться с локальным MCP-сервером: {ex.Message}",
        _ => ex.Message
    };
    private static string Display(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;
    private static string Limit(string value, int max) => value.Length <= max ? value : value[..max] + "…";
    private static void CopyText(string text) { try { Clipboard.SetText(text ?? string.Empty); } catch { } }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; OnPropertyChanged(name); return true;
    }
    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    public void Dispose() { _service?.Dispose(); _service = null; }
}

public sealed class RelayCommand(Action<object?> execute, Predicate<object?>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }
    public bool CanExecute(object? parameter) => canExecute?.Invoke(parameter) ?? true;
    public void Execute(object? parameter) => execute(parameter);
}

public sealed class AsyncCommand(Func<object?, Task> execute, Predicate<object?>? canExecute = null) : ICommand
{
    private bool _running;
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => !_running && (canExecute?.Invoke(parameter) ?? true);
    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        _running = true; RaiseCanExecuteChanged();
        try { await execute(parameter); }
        finally { _running = false; RaiseCanExecuteChanged(); }
    }
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
