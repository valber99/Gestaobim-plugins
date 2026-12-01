using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Gestaobim.Ai.Higgsfield;

/// <summary>O que uma ferramenta MCP devolveu: o texto, o JSON estruturado e o erro, como vieram.</summary>
public sealed record McpToolResult(bool IsError, string Text, JsonNode? Structured, JsonNode? Raw)
{
    /// <summary>Todo o conteudo em texto, para procurar um resultado ou uma URL sem saber o formato exato.</summary>
    public string AllText =>
        Text + (Structured is null ? "" : "\n" + Structured.ToJsonString());

    public string Describe() => string.IsNullOrWhiteSpace(Text) ? Raw?.ToJsonString() ?? "" : Text;
}

/// <summary>
/// Cliente MCP (Model Context Protocol) sobre HTTP: o transporte que a Higgsfield usa em https://mcp.higgsfield.ai/mcp.
/// Fala JSON-RPC 2.0, aceita resposta JSON ou SSE e guarda o identificador de sessao que o servidor mandar.
/// </summary>
public sealed class McpClient : IDisposable
{
    /// <summary>Versao do protocolo pedida no initialize; o servidor pode responder com outra.</summary>
    public const string ProtocolVersion = "2025-06-18";

    private static readonly TimeSpan RpcTimeout = TimeSpan.FromMinutes(10);

    private readonly HttpClient _http;
    private readonly string _url;
    private readonly IMcpTokenSource _tokens;
    private readonly string _clientName;
    private readonly string _clientVersion;
    private int _nextId = 1;
    private string? _sessionId;
    private bool _initialized;

    public McpClient(string url, IMcpTokenSource tokens, string clientName = "Gestão BIM", string clientVersion = "1.0", HttpClient? http = null)
    {
        _url = url;
        _tokens = tokens;
        _clientName = clientName;
        _clientVersion = clientVersion;
        _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    public string? ServerName { get; private set; }

    public string? ServerVersion { get; private set; }

    public IReadOnlyList<string> Tools { get; private set; } = [];

    /// <summary>Faz o handshake e descobre as ferramentas. Pode ser chamado de novo para religar a sessao.</summary>
    public async Task InitializeAsync(CancellationToken cancel = default)
    {
        var init = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = NextId(),
            ["method"] = "initialize",
            ["params"] = new JsonObject
            {
                ["protocolVersion"] = ProtocolVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = _clientName, ["version"] = _clientVersion },
            },
        };
        var node = await ExchangeAsync(init, cancel).ConfigureAwait(false);
        var info = node?["result"]?["serverInfo"];
        ServerName = info?["name"]?.GetValue<string>();
        ServerVersion = info?["version"]?.GetValue<string>();
        _initialized = true;
        await NotifyAsync("notifications/initialized", null, cancel).ConfigureAwait(false);
        Tools = await ListToolsAsync(cancel).ConfigureAwait(false);
    }

    public async Task<McpToolResult> CallAsync(string tool, JsonObject? arguments, CancellationToken cancel = default)
    {
        if (!_initialized) await InitializeAsync(cancel).ConfigureAwait(false);
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = NextId(),
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = arguments ?? new JsonObject() },
        };
        var node = await ExchangeAsync(message, cancel).ConfigureAwait(false);
        var result = node?["result"];
        if (result is null) throw new AiException($"A ferramenta \"{tool}\" da Higgsfield nao devolveu resultado.");
        var isError = result["isError"]?.GetValue<bool>() ?? false;
        var texts = new List<string>();
        if (result["content"] is JsonArray blocks)
        {
            foreach (var block in blocks)
            {
                if (block?["type"]?.GetValue<string>() == "text" && block["text"] is JsonValue value && value.TryGetValue<string>(out var text)) texts.Add(text);
            }
        }
        var structured = result["structuredContent"];
        return new McpToolResult(isError, string.Join("\n", texts), structured, result);
    }

    public void Dispose() => _http.Dispose();

    private int NextId() => Interlocked.Increment(ref _nextId);

    private async Task<IReadOnlyList<string>> ListToolsAsync(CancellationToken cancel)
    {
        var names = new List<string>();
        string? cursor = null;
        for (var page = 0; page < 10; page++)
        {
            var message = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = NextId(),
                ["method"] = "tools/list",
                ["params"] = cursor is null ? new JsonObject() : new JsonObject { ["cursor"] = cursor },
            };
            var node = await ExchangeAsync(message, cancel).ConfigureAwait(false);
            if (node?["result"]?["tools"] is not JsonArray tools) break;
            foreach (var tool in tools)
            {
                var name = tool?["name"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(name)) names.Add(name!);
            }
            cursor = node?["result"]?["nextCursor"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(cursor)) break;
        }
        return names;
    }

    private async Task NotifyAsync(string method, JsonObject? parameters, CancellationToken cancel)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (parameters is not null) message["params"] = parameters;
        try
        {
            await ExchangeAsync(message, cancel).ConfigureAwait(false);
        }
        catch (AiException)
        {
            // Aviso de inicializacao recusado nao impede o resto: o servidor ja respondeu ao initialize.
        }
    }

    private async Task<JsonNode?> ExchangeAsync(JsonObject message, CancellationToken cancel)
    {
        var id = message["id"] is JsonValue value && value.TryGetValue<int>(out var number) ? number : -1;
        var notification = id < 0;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(RpcTimeout);
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.TokenAsync(forceRefresh: attempt > 0, limit.Token).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Post, _url)
            {
                Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (!string.IsNullOrWhiteSpace(_sessionId)) request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
            if (_initialized) request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", ProtocolVersion);

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            }
            catch (TaskCanceledException) when (!cancel.IsCancellationRequested)
            {
                throw new AiException("A Higgsfield demorou demais para responder (10 minutos).");
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                {
                    await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);   // libera a conexao e renova o token
                    continue;
                }
                if (response.Headers.TryGetValues("Mcp-Session-Id", out var session)) _sessionId = session.FirstOrDefault();
                if (notification && (int)response.StatusCode is 200 or 202 or 204) return null;
                if (!response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
                    throw new AiException($"A Higgsfield respondeu {(int)response.StatusCode} ao falar com o MCP: {Redactor.Shorten(Redactor.Scrub(body), 300)}");
                }
                var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
                if (mediaType.Contains("event-stream", StringComparison.OrdinalIgnoreCase))
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
                    return await ReadSseAsync(stream, id, limit.Token).ConfigureAwait(false);
                }
                var text = await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(text)) return null;
                return ParseResponse(text, id, message["method"]?.GetValue<string>());
            }
        }
    }

    /// <summary>Le o fluxo SSE ate achar a resposta com o id pedido; avisos de progresso pelo caminho sao ignorados.</summary>
    public static async Task<JsonNode?> ReadSseAsync(Stream stream, int id, CancellationToken cancel)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var data = new StringBuilder();
        while (!cancel.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancel).ConfigureAwait(false);
            if (line is null) return null;
            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    var payload = data.ToString();
                    data.Clear();
                    var node = TryParse(payload);
                    if (node is not null && IsResponse(node, id)) return node;
                }
                continue;
            }
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                data.Append(line.Length > 5 ? line[5..].TrimStart() : "");
                data.Append('\n');
            }
        }
        return null;
    }

    public static bool IsResponse(JsonNode node, int id)
    {
        if (node is not JsonObject obj) return false;
        if (!obj.TryGetPropertyValue("id", out var nodeId) || nodeId is null) return false;
        var same = nodeId is JsonValue value && value.TryGetValue<int>(out var number)
            ? number == id
            : nodeId.ToString() == id.ToString();
        return same && (obj.ContainsKey("result") || obj.ContainsKey("error"));
    }

    public static JsonNode? TryParse(string payload)
    {
        try { return JsonNode.Parse(payload); }
        catch (JsonException) { return null; }
    }

    private static JsonNode ParseResponse(string text, int id, string? method)
    {
        var node = TryParse(text) ?? throw new AiException("A Higgsfield devolveu uma resposta que nao e JSON no MCP.");
        if (node["error"] is JsonObject error)
        {
            var message = error["message"]?.GetValue<string>() ?? error.ToJsonString();
            throw new AiException($"A Higgsfield recusou \"{method}\": {Redactor.Shorten(message, 300)}");
        }
        return node;
    }
}
