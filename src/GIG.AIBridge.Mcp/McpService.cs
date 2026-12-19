using System.Text.Json;
using System.Text.Json.Nodes;
using GIG.AIBridge.Core;

namespace GIG.AIBridge.Mcp;

public sealed record SceneReadOutcome(bool Executed, JsonElement? Result, string Message);

/// <summary>Безопасный фасад приложения: закрывает произвольные вызовы и разрешает лишь объявленный allowlist.</summary>
public sealed class McpService : IDisposable
{
    private readonly McpClient _client;
    private HashSet<string> _advertisedTools = new(StringComparer.Ordinal);
    public McpInitializeInfo? ServerInfo { get; private set; }

    public McpService(Uri endpoint, HttpClient? httpClient = null, TimeSpan? timeout = null) =>
        _client = new McpClient(endpoint, httpClient, timeout);

    public async Task<McpInitializeInfo> ConnectAsync(CancellationToken cancellationToken = default)
    {
        ServerInfo = await _client.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _client.NotifyInitializedAsync(cancellationToken).ConfigureAwait(false);
        var list = await _client.ListToolsAsync(cancellationToken).ConfigureAwait(false);
        _advertisedTools = ReadAdvertisedTools(list);
        return ServerInfo;
    }

    public async Task<JsonElement> ListToolsetsAsync(CancellationToken cancellationToken = default)
    {
        var result = await CallMetaToolAsync("list_toolsets", new JsonObject(), cancellationToken).ConfigureAwait(false);
        return result;
    }

    public Task<JsonElement> DescribeToolsetsAsync(IEnumerable<string> names, bool includeSchemas = false, CancellationToken cancellationToken = default)
    {
        OperationPolicy.DemandMetaTool("describe_toolsets");
        return CallMetaToolAsync("describe_toolsets", new JsonObject
        {
            ["toolset_names"] = JsonSerializer.SerializeToNode(names.ToArray()),
            ["include_schemas"] = includeSchemas
        }, cancellationToken);
    }

    public Task<JsonElement> DescribeToolsAsync(IEnumerable<string> names, CancellationToken cancellationToken = default)
    {
        OperationPolicy.DemandMetaTool("describe_tools");
        return CallMetaToolAsync("describe_tools", new JsonObject
        {
            ["tool_names"] = JsonSerializer.SerializeToNode(names.ToArray())
        }, cancellationToken);
    }

    public async Task<SceneReadOutcome> InvokeSceneReadAsync(string qualifiedName, CancellationToken cancellationToken = default)
    {
        var (toolset, tool) = OperationPolicy.DemandSceneRead(qualifiedName);
        var schemaResult = await DescribeToolsAsync([qualifiedName], cancellationToken).ConfigureAwait(false);
        var schema = ToolArgumentSchema.TryRead(schemaResult, qualifiedName);
        if (!schema.Found)
            return new SceneReadOutcome(false, null, $"Схему аргументов '{qualifiedName}' не удалось распознать. Вызов не выполнялся. Ответ describe_tools:\n{McpContentReader.GetText(schemaResult)}");
        if (schema.Required.Count > 0)
            return new SceneReadOutcome(false, null, $"Метод '{qualifiedName}' требует аргументы: {string.Join(", ", schema.Required)}. Интерфейс версии 0.1.0 не запрашивает и не подставляет неизвестные значения; метод не выполнялся.");

        var callArguments = new JsonObject
        {
            ["toolset_name"] = toolset,
            ["tool_name"] = tool,
            ["arguments"] = new JsonObject()
        };
        var result = await CallMetaToolAsync("call_tool", callArguments, cancellationToken).ConfigureAwait(false);
        return new SceneReadOutcome(true, result, McpContentReader.GetText(result));
    }

    private async Task<JsonElement> CallMetaToolAsync(string name, JsonObject arguments, CancellationToken cancellationToken)
    {
        OperationPolicy.DemandMetaTool(name);
        if (_advertisedTools.Count == 0) throw new InvalidOperationException("Список tools/list не получен; MCP-инструменты не вызываются до успешной инициализации.");
        if (!_advertisedTools.Contains(name)) throw new McpProtocolException($"Сервер не объявил требуемый метаинструмент '{name}' в tools/list.");
        return await _client.CallToolAsync(name, arguments, cancellationToken).ConfigureAwait(false);
    }

    private static HashSet<string> ReadAdvertisedTools(JsonElement response)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!response.TryGetProperty("result", out var value) || !value.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array)
            return result;
        foreach (var item in tools.EnumerateArray())
            if (item.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String && name.GetString() is { } toolName)
                result.Add(toolName);
        return result;
    }

    public void Dispose() => _client.Dispose();
}

internal sealed record ToolArgumentSchema(bool Found, IReadOnlyList<string> Required)
{
    public static ToolArgumentSchema TryRead(JsonElement result, string qualifiedName)
    {
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in content.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String) continue;
                try
                {
                    using var parsed = JsonDocument.Parse(text.GetString() ?? string.Empty);
                    var found = Search(parsed.RootElement, qualifiedName);
                    if (found.Found) return found;
                }
                catch (JsonException) { }
            }
        }
        return Search(result, qualifiedName);
    }

    private static ToolArgumentSchema Search(JsonElement node, string qualifiedName)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            var matches = false;
            if (node.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                matches = name.GetString() == qualifiedName || name.GetString() == qualifiedName[(qualifiedName.LastIndexOf('.') + 1)..];
            if (matches)
            {
                foreach (var key in new[] { "inputSchema", "input_schema", "parameters", "schema" })
                {
                    if (!node.TryGetProperty(key, out var schema)) continue;
                    if (schema.ValueKind != JsonValueKind.Object) return new ToolArgumentSchema(true, Array.Empty<string>());
                    if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
                        return new ToolArgumentSchema(true, required.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray());
                    return new ToolArgumentSchema(true, Array.Empty<string>());
                }
                // Объект соответствующего инструмента без схемы считается неизвестным, а не безаргументным.
                return new ToolArgumentSchema(false, Array.Empty<string>());
            }
            foreach (var property in node.EnumerateObject())
            {
                var found = Search(property.Value, qualifiedName);
                if (found.Found) return found;
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray())
            {
                var found = Search(item, qualifiedName);
                if (found.Found) return found;
            }
        }
        return new ToolArgumentSchema(false, Array.Empty<string>());
    }
}
