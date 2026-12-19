using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GIG.AIBridge.Mcp;

public sealed class McpProtocolException(string message) : Exception(message);
public sealed class McpRemoteException(int code, string message, JsonElement? data = null)
    : Exception($"Ошибка JSON-RPC {code}: {message}")
{
    public int Code { get; } = code;
    public JsonElement? ErrorData { get; } = data;
}

public sealed record McpInitializeInfo(string ProtocolVersion, string ServerName, string ServerVersion,
    string? ProjectName, string? EngineVersion, string? EngineDirectory, string? ProjectDirectory, string? ProjectFile);

/// <summary>Минимальный JSON-RPC 2.0 клиент для MCP Streamable HTTP. Принимает только HTTP loopback endpoint.</summary>
public sealed class McpClient : IDisposable
{
    public const string RequestedProtocolVersion = "2025-06-18";
    private readonly Uri _endpoint;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly TimeSpan _timeout;
    private long _requestId;
    private string? _sessionId;
    private string? _protocolVersion;
    private bool _disposed;

    public string? SessionId => _sessionId;
    public string? NegotiatedProtocolVersion => _protocolVersion;

    public McpClient(Uri endpoint, HttpClient? httpClient = null, TimeSpan? timeout = null)
    {
        ValidateEndpoint(endpoint);
        _endpoint = endpoint;
        _timeout = timeout ?? TimeSpan.FromSeconds(25);
        _ownsHttp = httpClient is null;
        _http = httpClient ?? new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = _timeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        }) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public static void ValidateEndpoint(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != Uri.UriSchemeHttp || !string.IsNullOrEmpty(endpoint.UserInfo) ||
            !string.IsNullOrEmpty(endpoint.Query) || !string.IsNullOrEmpty(endpoint.Fragment))
            throw new ArgumentException("MCP разрешён только по HTTP через loopback (127.0.0.1, ::1 или localhost), без учётных данных.", nameof(endpoint));
        var host = endpoint.DnsSafeHost.Trim('[', ']');
        if (!(IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip) || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Удалённые MCP-адреса запрещены; используйте loopback.", nameof(endpoint));
    }

    public async Task<McpInitializeInfo> InitializeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var response = await SendRequestAsync("initialize", new
        {
            protocolVersion = RequestedProtocolVersion,
            capabilities = new { },
            clientInfo = new { name = "GIG-AI-Bridge", version = "0.1.0" }
        }, includeProtocolHeader: false, cancellationToken).ConfigureAwait(false);
        var result = response.GetProperty("result");
        var protocol = GetString(result, "protocolVersion") ?? RequestedProtocolVersion;
        _protocolVersion = protocol;
        var server = result.TryGetProperty("serverInfo", out var serverInfo) ? serverInfo : default;
        var meta = result.TryGetProperty("_meta", out var metadata) ? metadata : default;
        var instance = meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("com.epicgames.unrealengine/instance", out var unreal) ? unreal : default;
        return new McpInitializeInfo(protocol,
            GetString(server, "name") ?? "Неизвестный сервер",
            GetString(server, "version") ?? "Неизвестно",
            GetString(instance, "projectName"), GetString(instance, "engineVersion"),
            GetString(instance, "engineDirectory"), GetString(instance, "projectDirectory"), GetString(instance, "projectFile"));
    }

    public async Task NotifyInitializedAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (_protocolVersion is null) throw new InvalidOperationException("Сначала выполните initialize.");
        using var timeoutCts = CreateTimeoutToken(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint);
        ApplyHeaders(request, includeProtocolHeader: true);
        request.Content = new StringContent("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        CaptureSessionId(response);
        if (!response.IsSuccessStatusCode)
            throw await CreateHttpExceptionAsync(response, timeoutCts.Token).ConfigureAwait(false);
        // 202 без тела — обычный ответ на уведомление. Не ожидаем JSON-RPC response.
    }

    public Task<JsonElement> ListToolsAsync(CancellationToken cancellationToken = default) =>
        SendRequestAsync("tools/list", new { }, includeProtocolHeader: true, cancellationToken);

    internal async Task<JsonElement> CallToolAsync(string name, JsonObject arguments, CancellationToken cancellationToken = default)
    {
        var response = await SendRequestAsync("tools/call", new { name, arguments }, true, cancellationToken).ConfigureAwait(false);
        var result = response.GetProperty("result");
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("isError", out var error) && error.ValueKind == JsonValueKind.True)
            throw new McpProtocolException($"MCP-инструмент '{name}' вернул isError=true: {ExtractContent(result)}");
        return result.Clone();
    }

    private async Task<JsonElement> SendRequestAsync(string method, object parameters, bool includeProtocolHeader, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        using var timeoutCts = CreateTimeoutToken(cancellationToken);
        var id = Interlocked.Increment(ref _requestId);
        var payload = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });
        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint);
        ApplyHeaders(request, includeProtocolHeader);
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        CaptureSessionId(response);
        if (!response.IsSuccessStatusCode) throw await CreateHttpExceptionAsync(response, timeoutCts.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Accepted || response.Content.Headers.ContentLength == 0)
            throw new McpProtocolException($"Сервер вернул пустой ответ на запрос '{method}', ожидался JSON-RPC response.");

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        JsonDocument document;
        if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            document = await ReadSseResponseAsync(stream, id, timeoutCts.Token).ConfigureAwait(false);
        }
        else if (string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(mediaType))
        {
            var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
            document = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false);
        }
        else
        {
            throw new McpProtocolException($"Неожиданный Content-Type MCP: '{mediaType ?? "не задан"}'.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (!root.TryGetProperty("jsonrpc", out var version) || version.GetString() != "2.0")
                throw new McpProtocolException("Ответ сервера не соответствует JSON-RPC 2.0.");
            if (!root.TryGetProperty("id", out var responseId) || !IdMatches(responseId, id))
                throw new McpProtocolException($"Идентификатор ответа не совпал с запросом {id}.");
            if (root.TryGetProperty("error", out var errorNode))
            {
                var code = errorNode.TryGetProperty("code", out var codeNode) && codeNode.TryGetInt32(out var parsedCode) ? parsedCode : -32000;
                var message = errorNode.TryGetProperty("message", out var messageNode) ? messageNode.GetString() ?? "Неизвестная ошибка" : "Неизвестная ошибка";
                JsonElement? data = errorNode.TryGetProperty("data", out var dataNode) ? dataNode.Clone() : null;
                throw new McpRemoteException(code, message, data);
            }
            if (!root.TryGetProperty("result", out var result)) throw new McpProtocolException("В ответе отсутствуют поля result и error.");
            return root.Clone();
        }
    }

    private async Task<JsonDocument> ReadSseResponseAsync(Stream stream, long expectedId, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 1024, leaveOpen: true);
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0)
            {
                var parsed = TryParseSseData(data.ToString(), expectedId);
                if (parsed is not null) return parsed;
                data.Clear();
                continue;
            }
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0) data.Append('\n');
                var value = line[5..];
                if (value.StartsWith(' ')) value = value[1..];
                data.Append(value);
            }
        }
        var final = TryParseSseData(data.ToString(), expectedId);
        return final ?? throw new McpProtocolException($"Поток SSE завершился без ответа с идентификатором {expectedId}.");
    }

    private static JsonDocument? TryParseSseData(string data, long expectedId)
    {
        if (string.IsNullOrWhiteSpace(data)) return null;
        try
        {
            var parsed = JsonDocument.Parse(data);
            if (parsed.RootElement.TryGetProperty("id", out var id) && IdMatches(id, expectedId)) return parsed;
            parsed.Dispose();
        }
        catch (JsonException) { }
        return null;
    }

    private void ApplyHeaders(HttpRequestMessage request, bool includeProtocolHeader)
    {
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (includeProtocolHeader && _protocolVersion is not null)
            request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", _protocolVersion);
        if (!string.IsNullOrEmpty(_sessionId)) request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
    }

    private void CaptureSessionId(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("Mcp-Session-Id", out var values))
            _sessionId = values.FirstOrDefault();
    }

    private CancellationTokenSource CreateTimeoutToken(CancellationToken external)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(external);
        cts.CancelAfter(_timeout);
        return cts;
    }

    private static async Task<Exception> CreateHttpExceptionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (body.Length > 600) body = body[..600];
        return new McpProtocolException($"HTTP {(int)response.StatusCode} ({response.ReasonPhrase}) от MCP-сервера. {body}");
    }

    private static bool IdMatches(JsonElement id, long expected) => id.ValueKind switch
    {
        JsonValueKind.Number => id.TryGetInt64(out var value) && value == expected,
        JsonValueKind.String => long.TryParse(id.GetString(), out var value) && value == expected,
        _ => false
    };

    private static string? GetString(JsonElement node, string property) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static string ExtractContent(JsonElement result)
    {
        if (result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            return string.Join("\n", content.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object && x.TryGetProperty("text", out _))
                .Select(x => x.GetProperty("text").GetString()));
        return result.GetRawText();
    }

    private void ThrowIfDisposed() { if (_disposed) throw new ObjectDisposedException(nameof(McpClient)); }
    public void Dispose() { if (_disposed) return; _disposed = true; if (_ownsHttp) _http.Dispose(); }
}
