using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using GIG.AIBridge.Core;
using GIG.AIBridge.Mcp;
using Xunit;

namespace GIG.AIBridge.Tests;

public sealed class McpTests
{
    private static readonly Uri Endpoint = new("http://127.0.0.1:8000/mcp");

    [Fact]
    public async Task Initialize_ParsesServerAndUnrealMetadata_AndCapturesSession()
    {
        var handler = new QueueHandler((request, _) => JsonResponse(request,
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"protocolVersion\":\"2025-06-18\",\"serverInfo\":{\"name\":\"unreal-mcp\",\"version\":\"1.2\"},\"_meta\":{\"com.epicgames.unrealengine/instance\":{\"projectName\":\"GIG\",\"engineVersion\":\"5.9.0-61469031\",\"projectDirectory\":\"C:\\\\GIG\"}}}}",
            session: "test-session"));
        using var http = new HttpClient(handler);
        using var client = new McpClient(Endpoint, http);
        var info = await client.InitializeAsync();
        Assert.Equal("unreal-mcp", info.ServerName);
        Assert.Equal("GIG", info.ProjectName);
        Assert.Equal("5.9.0-61469031", info.EngineVersion);
        Assert.Equal("C:\\GIG", info.ProjectDirectory);
        Assert.Equal("test-session", client.SessionId);
        Assert.Contains("application/json", handler.LastAccept);
        Assert.Contains("text/event-stream", handler.LastAccept);
        await client.NotifyInitializedAsync();
        Assert.Equal("test-session", handler.LastSessionHeader);
        Assert.Equal("2025-06-18", handler.LastProtocolHeader);
    }

    [Fact]
    public async Task HandlesApplicationJsonAndChecksRequestIdentifier()
    {
        var handler = new QueueHandler((request, _) => JsonResponse(request, "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"ok\":true}}"));
        using var http = new HttpClient(handler);
        using var client = new McpClient(Endpoint, http);
        var info = await client.InitializeAsync();
        Assert.Equal(McpClient.RequestedProtocolVersion, info.ProtocolVersion);
        Assert.Throws<McpProtocolException>(() => new McpClient(Endpoint, new HttpClient(new QueueHandler((_, _) => JsonResponse(null, "{\"jsonrpc\":\"2.0\",\"id\":99,\"result\":{}}")))).InitializeAsync().GetAwaiter().GetResult());
    }

    [Fact]
    public async Task ReadsSseJsonRpcResponse()
    {
        var handler = new QueueHandler((request, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("event: message\ndata: {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"protocolVersion\":\"2025-06-18\",\"serverInfo\":{\"name\":\"sse-server\",\"version\":\"1\"}}}\n\n", Encoding.UTF8)
            };
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(response);
        });
        using var http = new HttpClient(handler);
        using var client = new McpClient(Endpoint, http);
        var info = await client.InitializeAsync();
        Assert.Equal("sse-server", info.ServerName);
    }

    [Fact]
    public async Task ThrowsForJsonRpcError()
    {
        var handler = new QueueHandler((request, _) => JsonResponse(request, "{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"code\":-32001,\"message\":\"denied\"}}"));
        using var http = new HttpClient(handler);
        using var client = new McpClient(Endpoint, http);
        var ex = await Assert.ThrowsAsync<McpRemoteException>(() => client.InitializeAsync());
        Assert.Equal(-32001, ex.Code);
        Assert.Contains("denied", ex.Message);
    }

    [Fact]
    public async Task ThrowsForToolIsError()
    {
        var handler = new QueueHandler((request, _) =>
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var parsed = JsonDocument.Parse(body);
            var root = parsed.RootElement;
            var id = root.TryGetProperty("id", out var idNode) ? idNode.GetInt64() : 0;
            var method = root.GetProperty("method").GetString();
            if (method == "initialize") return JsonResponse(request, $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"protocolVersion\":\"2025-06-18\",\"serverInfo\":{{\"name\":\"s\",\"version\":\"1\"}}}}}}");
            if (method == "notifications/initialized") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
            if (method == "tools/list") return JsonResponse(request, $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"tools\":[{{\"name\":\"list_toolsets\"}}]}}}}");
            return JsonResponse(request, $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"isError\":true,\"content\":[{{\"type\":\"text\",\"text\":\"tool failed\"}}]}}}}");
        });
        using var http = new HttpClient(handler);
        using var service = new McpService(Endpoint, http);
        await service.ConnectAsync();
        await Assert.ThrowsAsync<McpProtocolException>(() => service.ListToolsetsAsync());
    }

    [Fact]
    public async Task MissingSessionIdIsSupportedAndNoSessionHeaderIsSent()
    {
        var calls = 0;
        var handler = new QueueHandler((request, _) =>
        {
            calls++;
            if (calls == 1) return JsonResponse(request, "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"protocolVersion\":\"2025-06-18\",\"serverInfo\":{\"name\":\"s\",\"version\":\"1\"}}}");
            if (calls == 2) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
            return JsonResponse(request, "{\"jsonrpc\":\"2.0\",\"id\":2,\"result\":{\"tools\":[]}}");
        });
        using var http = new HttpClient(handler);
        using var client = new McpClient(Endpoint, http);
        await client.InitializeAsync();
        Assert.Null(client.SessionId);
        await client.NotifyInitializedAsync();
        await client.ListToolsAsync();
        Assert.Null(handler.LastSessionHeader);
    }

    [Fact]
    public void RejectsRemoteEndpoints()
    {
        Assert.Throws<ArgumentException>(() => new McpClient(new Uri("http://192.0.2.1:8000/mcp")));
        Assert.Throws<ArgumentException>(() => new McpClient(new Uri("https://127.0.0.1:8000/mcp")));
    }

    [Fact]
    public void RejectsUnsupportedSceneOperations()
    {
        Assert.Throws<UnauthorizedAccessException>(() => OperationPolicy.DemandSceneRead("EditorToolset.ActorToolset.DeleteActor"));
        Assert.Throws<UnauthorizedAccessException>(() => OperationPolicy.DemandMetaTool("run_python"));
    }

    [Fact]
    public void ParsesMultilineToolsetTextWithoutTreatingNestedBulletsAsToolsets()
    {
        var parsed = McpToolsetParser.Parse("""
            Available toolsets:
            - EditorToolset.LevelToolset: Работа с уровнями
              Чтение текущего уровня.
              - Поиск объектов
            - EditorToolset.ActorToolset: Работа с акторами
              Второе описание.
            """);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("EditorToolset.LevelToolset", parsed[0].Name);
        Assert.Contains("- Поиск объектов", parsed[0].Description);
        Assert.Equal("EditorToolset.ActorToolset", parsed[1].Name);
    }

    [Fact]
    public async Task UnavailableServerSurfacesNetworkFailure()
    {
        var handler = new QueueHandler((_, _) => throw new HttpRequestException("offline"));
        using var http = new HttpClient(handler);
        using var client = new McpClient(Endpoint, http, TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.InitializeAsync());
    }

    [Fact]
    public async Task ServiceInvokesOnlyAllowlistedReadAfterSchemaHasNoRequiredArguments()
    {
        string? invokedToolset = null;
        string? invokedTool = null;
        var handler = new QueueHandler((request, _) =>
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var parsed = JsonDocument.Parse(body);
            var root = parsed.RootElement;
            var method = root.GetProperty("method").GetString();
            if (method == "initialize") return JsonResponse(request, "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"protocolVersion\":\"2025-06-18\",\"serverInfo\":{\"name\":\"test\",\"version\":\"1\"}}}");
            if (method == "notifications/initialized") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
            if (method == "tools/list") return JsonResponse(request, "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"tools\":[{\"name\":\"describe_tools\"},{\"name\":\"call_tool\"}]}}");
            var toolName = root.GetProperty("params").GetProperty("name").GetString();
            if (toolName == "describe_tools")
                return JsonResponse(request, "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"{\\\"tools\\\":[{\\\"name\\\":\\\"GetCurrentLevel\\\",\\\"inputSchema\\\":{\\\"type\\\":\\\"object\\\",\\\"properties\\\":{}}}]}\"}]}}");
            var args = root.GetProperty("params").GetProperty("arguments");
            invokedToolset = args.GetProperty("toolset_name").GetString();
            invokedTool = args.GetProperty("tool_name").GetString();
            return JsonResponse(request, "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"Current level: Main\"}]}}");
        });
        using var http = new HttpClient(handler);
        using var service = new McpService(Endpoint, http);
        await service.ConnectAsync();
        var outcome = await service.InvokeSceneReadAsync("EditorToolset.LevelToolset.GetCurrentLevel");
        Assert.True(outcome.Executed);
        Assert.Equal("EditorToolset.LevelToolset", invokedToolset);
        Assert.Equal("GetCurrentLevel", invokedTool);
    }

    [Fact]
    public async Task ServiceDoesNotInvokeSceneToolWhenItsSchemaCannotBeRead()
    {
        var toolCalls = 0;
        var handler = new QueueHandler((request, _) =>
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var parsed = JsonDocument.Parse(body);
            var method = parsed.RootElement.GetProperty("method").GetString();
            if (method == "initialize") return JsonResponse(request, "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"protocolVersion\":\"2025-06-18\",\"serverInfo\":{\"name\":\"test\",\"version\":\"1\"}}}");
            if (method == "notifications/initialized") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted));
            if (method == "tools/list") return JsonResponse(request, "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"tools\":[{\"name\":\"describe_tools\"},{\"name\":\"call_tool\"}]}}");
            toolCalls++;
            return JsonResponse(request, "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"content\":[{\"type\":\"text\",\"text\":\"No parseable schema\"}]}}");
        });
        using var http = new HttpClient(handler);
        using var service = new McpService(Endpoint, http);
        await service.ConnectAsync();
        var outcome = await service.InvokeSceneReadAsync("EditorToolset.LevelToolset.GetFolders");
        Assert.False(outcome.Executed);
        Assert.Contains("не удалось распознать", outcome.Message);
        Assert.Equal(1, toolCalls); // Только describe_tools; call_tool с фактическим действием не отправлялся.
    }

    private static Task<HttpResponseMessage> JsonResponse(HttpRequestMessage? request, string body, string? session = null)
    {
        var id = "1";
        if (request?.Content is not null)
        {
            using var parsed = JsonDocument.Parse(request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
            if (parsed.RootElement.TryGetProperty("id", out var idNode)) id = idNode.GetRawText();
        }
        // Tests passing explicit ids may use a different id; replace only the leading placeholder.
        if (body.Contains("\"id\":1", StringComparison.Ordinal) && id != "1") body = body.Replace("\"id\":1", $"\"id\":{id}", StringComparison.Ordinal);
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (session is not null) response.Headers.TryAddWithoutValidation("Mcp-Session-Id", session);
        return Task.FromResult(response);
    }

    private sealed class QueueHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public string LastAccept { get; private set; } = string.Empty;
        public string? LastSessionHeader { get; private set; }
        public string? LastProtocolHeader { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastAccept = string.Join(",", request.Headers.Accept.Select(x => x.MediaType));
            LastSessionHeader = request.Headers.TryGetValues("Mcp-Session-Id", out var v) ? v.FirstOrDefault() : null;
            LastProtocolHeader = request.Headers.TryGetValues("MCP-Protocol-Version", out var p) ? p.FirstOrDefault() : null;
            return send(request, cancellationToken);
        }
    }

}
