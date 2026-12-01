using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Gestaobim.Ai.Higgsfield;

/// <summary>A conta Higgsfield conectada por OAuth: o token fica cifrado com a DPAPI, so deste usuario.</summary>
public sealed class HiggsfieldSession
{
    public string ClientId { get; set; } = "";
    public string RedirectUri { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
    public string Email { get; set; } = "";
    public string Plan { get; set; } = "";

    /// <summary>Verdadeiro quando ha token (de acesso ou de renovacao) guardado.</summary>
    public bool HasTokens => !string.IsNullOrWhiteSpace(AccessToken) || !string.IsNullOrWhiteSpace(RefreshToken);

    /// <summary>Verdadeiro quando o token de acesso serve para agora (sem precisar renovar).</summary>
    public bool TokenFresh => !string.IsNullOrWhiteSpace(AccessToken) && ExpiresAt - DateTimeOffset.UtcNow > TimeSpan.FromSeconds(90);

    public string Label => string.IsNullOrWhiteSpace(Email) ? "conta Higgsfield" : Email;

    public HiggsfieldSession Copy() => (HiggsfieldSession)MemberwiseClone();
}

/// <summary>Guarda a sessao em arquivo cifrado com a DPAPI, na pasta privada do usuario.</summary>
public static class HiggsfieldStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public static string FilePath => Path.Combine(GbAiPaths.SettingsDir, "higgsfield.dat");

    public static HiggsfieldSession? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var plain = Dpapi.Unprotect(File.ReadAllBytes(FilePath));
            return JsonSerializer.Deserialize<HiggsfieldSession>(plain, Json);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or IOException)
        {
            return null;   // outro usuario do Windows, arquivo danificado ou apagado: trata como desconectado
        }
    }

    public static void Save(HiggsfieldSession session)
    {
        GbAiPaths.EnsurePrivate(GbAiPaths.SettingsDir);
        WriteAtomic(FilePath, Dpapi.Protect(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(session, Json))));
    }

    public static void Clear()
    {
        try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch (IOException) { }
    }

    private static void WriteAtomic(string path, byte[] content)
    {
        var temp = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(temp, content);
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>PKCE (S256) do login OAuth. Publico para o teste conferir o desafio.</summary>
public static class Pkce
{
    public static string CreateVerifier() => Base64Url(RandomNumberGenerator.GetBytes(48));

    public static string Challenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// Login da conta Higgsfield pelo OAuth do servidor MCP (Authorization Code + PKCE, cliente publico registrado na hora)
/// e o token pronto para o cliente MCP. Nao pede chave de API e nao passa por nenhuma tela de terceiro.
/// </summary>
public static class HiggsfieldAuth
{
    public const string McpUrl = "https://mcp.higgsfield.ai/mcp";
    public const string Authority = "https://higgsfield.ai/_clerk";
    public const string Scope = "openid email offline_access";

    public const string NotConnectedMessage =
        "Sua conta Higgsfield nao esta conectada. Abra \"Configurar IA\" e clique em \"Conectar conta Higgsfield\".";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    public static HiggsfieldSession? Current => HiggsfieldStore.Load();

    public static bool IsConnected => HiggsfieldStore.Load()?.HasTokens == true;

    /// <summary>Token de acesso valido, renovando com o refresh token quando preciso.</summary>
    public static async Task<string> TokenAsync(bool forceRefresh, CancellationToken cancel = default)
    {
        var session = HiggsfieldStore.Load();
        if (session is null || !session.HasTokens) throw new AiException(NotConnectedMessage);
        if (!forceRefresh && session.TokenFresh) return session.AccessToken;
        if (string.IsNullOrWhiteSpace(session.RefreshToken))
        {
            HiggsfieldStore.Clear();
            throw new AiException(NotConnectedMessage);
        }
        return await RefreshAsync(session, cancel).ConfigureAwait(false);
    }

    /// <summary>Abre o navegador, espera o retorno no endereco local e devolve a conta conectada.</summary>
    public static async Task<HiggsfieldSession> LoginAsync(TimeSpan timeout, CancellationToken cancel = default)
    {
        var session = HiggsfieldStore.Load() ?? new HiggsfieldSession();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(timeout);

        var listener = BindLoopback(session);
        try
        {
            var redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/callback";
            if (string.IsNullOrWhiteSpace(session.ClientId) || !string.Equals(session.RedirectUri, redirect, StringComparison.Ordinal))
            {
                session.ClientId = await RegisterAsync(redirect, limit.Token).ConfigureAwait(false);
                session.RedirectUri = redirect;
            }

            var verifier = Pkce.CreateVerifier();
            var state = Pkce.Base64Url(RandomNumberGenerator.GetBytes(16));
            var authorize = BuildAuthorizeUrl(session.ClientId, redirect, state, Pkce.Challenge(verifier));
            OpenBrowser(authorize);

            var callback = await WaitCallbackAsync(listener, state, limit.Token).ConfigureAwait(false);
            if (callback.TryGetValue("error", out var error))
                throw new AiException("O login na Higgsfield foi recusado: " + Describe(error, callback));
            if (!callback.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code))
                throw new AiException("A Higgsfield nao devolveu o codigo de autorizacao. Tente conectar de novo.");

            var tokens = await ExchangeAsync(session.ClientId, redirect, code, verifier, limit.Token).ConfigureAwait(false);
            session.AccessToken = tokens.AccessToken;
            session.RefreshToken = tokens.RefreshToken;
            session.ExpiresAt = tokens.ExpiresAt;
            await FillProfileAsync(session, limit.Token).ConfigureAwait(false);
            HiggsfieldStore.Save(session);
            return session;
        }
        finally
        {
            try { listener.Stop(); } catch (Exception) { }
        }
    }

    /// <summary>Desconecta: apaga o token do disco e tenta revogar do lado da Higgsfield (sem depender disso).</summary>
    public static void Disconnect()
    {
        var session = HiggsfieldStore.Load();
        HiggsfieldStore.Clear();
        if (session is null || string.IsNullOrWhiteSpace(session.RefreshToken)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                using var content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["token"] = session.RefreshToken,
                    ["client_id"] = session.ClientId,
                    ["token_type_hint"] = "refresh_token",
                });
                using var request = new HttpRequestMessage(HttpMethod.Post, Authority + "/oauth/token/revoke") { Content = content };
                using var response = await Http.SendAsync(request).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        });
    }

    public static string BuildAuthorizeUrl(string clientId, string redirectUri, string state, string challenge) =>
        Authority + "/oauth/authorize"
        + "?response_type=code"
        + "&client_id=" + Uri.EscapeDataString(clientId)
        + "&redirect_uri=" + Uri.EscapeDataString(redirectUri)
        + "&scope=" + Uri.EscapeDataString(Scope)
        + "&state=" + Uri.EscapeDataString(state)
        + "&code_challenge=" + Uri.EscapeDataString(challenge)
        + "&code_challenge_method=S256";

    /// <summary>Le o codigo (ou o erro) da primeira linha do pedido HTTP que o navegador faz de volta.</summary>
    public static Dictionary<string, string> ParseCallback(string requestTarget)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var mark = requestTarget.IndexOf('?');
        if (mark < 0) return result;   // /callback sem parametro nenhum
        var query = requestTarget[(mark + 1)..];
        var hash = query.IndexOf('#');
        if (hash >= 0) query = query[..hash];
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = eq < 0 ? pair : pair[..eq];
            var value = eq < 0 ? "" : pair[(eq + 1)..];
            try { result[Uri.UnescapeDataString(key)] = Uri.UnescapeDataString(value.Replace('+', ' ')); }
            catch (UriFormatException) { result[key] = value; }
        }
        return result;
    }

    private static TcpListener BindLoopback(HiggsfieldSession session)
    {
        // Tenta a porta que o cliente registrado ja usa; se estiver ocupada, outra porta e um cliente novo.
        if (Uri.TryCreate(session.RedirectUri, UriKind.Absolute, out var old) && old.Port > 0)
        {
            try
            {
                var reuse = new TcpListener(IPAddress.Loopback, old.Port);
                reuse.Start();
                return reuse;
            }
            catch (SocketException)
            {
            }
        }
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return listener;
    }

    private static void OpenBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            throw new AiException("Nao foi possivel abrir o navegador para o login da Higgsfield: " + error.Message);
        }
    }

    private static async Task<Dictionary<string, string>> WaitCallbackAsync(TcpListener listener, string expectedState, CancellationToken cancel)
    {
        using var client = await listener.AcceptTcpClientAsync(cancel).ConfigureAwait(false);
        using var stream = client.GetStream();
        var buffer = new byte[8192];
        var text = new StringBuilder();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var read = await stream.ReadAsync(buffer, cancel).ConfigureAwait(false);
            if (read <= 0) break;
            text.Append(Encoding.ASCII.GetString(buffer, 0, read));
            if (text.ToString().Contains("\r\n\r\n", StringComparison.Ordinal)) break;
        }
        var lines = text.ToString().Split("\r\n");
        var target = lines.Length > 0 && lines[0].Split(' ').Length >= 2 ? lines[0].Split(' ')[1] : "/callback";
        var values = ParseCallback(target);
        var ok = values.TryGetValue("state", out var state) && string.Equals(state, expectedState, StringComparison.Ordinal);
        if (!ok && !values.ContainsKey("error"))
        {
            // Endereco antigo aberto em outra aba ou pedido de terceiro: responde e espera o pedido certo.
            await WriteAsync(stream, 400, "Pedido inesperado. Feche esta aba e conclua o login na janela do navegador.", cancel).ConfigureAwait(false);
            return await WaitCallbackAsync(listener, expectedState, cancel).ConfigureAwait(false);
        }
        var body = ok
            ? "<h3>Higgsfield conectada ao Gestão BIM</h3><p>Pode fechar esta aba e voltar ao Revit.</p>"
            : "<h3>Login nao concluido</h3><p>Volte ao Revit e tente conectar de novo.</p>";
        await WriteAsync(stream, 200, body, cancel).ConfigureAwait(false);
        return values;
    }

    private static async Task WriteAsync(NetworkStream stream, int status, string html, CancellationToken cancel)
    {
        var body = Encoding.UTF8.GetBytes("<!doctype html><html lang=pt-BR><meta charset=utf-8><title>Gestão BIM</title>" + html);
        var reason = status == 200 ? "OK" : "Bad Request";
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head, cancel).ConfigureAwait(false);
        await stream.WriteAsync(body, cancel).ConfigureAwait(false);
        await stream.FlushAsync(cancel).ConfigureAwait(false);
    }

    private static async Task<string> RegisterAsync(string redirectUri, CancellationToken cancel)
    {
        var body = new JsonObject
        {
            ["client_name"] = "Gestão BIM (Revit)",
            ["redirect_uris"] = new JsonArray(redirectUri),
            ["grant_types"] = new JsonArray("authorization_code", "refresh_token"),
            ["response_types"] = new JsonArray("code"),
            ["token_endpoint_auth_method"] = "none",
            ["scope"] = Scope,
        };
        var node = await PostJsonAsync(Authority + "/oauth/register", body, cancel).ConfigureAwait(false);
        var id = node?["client_id"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(id)) throw new AiException("A Higgsfield nao devolveu o identificador do aplicativo no login.");
        return id;
    }

    private sealed record Tokens(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt);

    private static async Task<Tokens> ExchangeAsync(string clientId, string redirect, string code, string verifier, CancellationToken cancel)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirect,
            ["client_id"] = clientId,
            ["code_verifier"] = verifier,
        });
        return await TokenRequestAsync(content, cancel).ConfigureAwait(false);
    }

    private static async Task<string> RefreshAsync(HiggsfieldSession session, CancellationToken cancel)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = session.RefreshToken,
            ["client_id"] = session.ClientId,
        });
        try
        {
            var tokens = await TokenRequestAsync(content, cancel).ConfigureAwait(false);
            session.AccessToken = tokens.AccessToken;
            if (!string.IsNullOrWhiteSpace(tokens.RefreshToken)) session.RefreshToken = tokens.RefreshToken;
            session.ExpiresAt = tokens.ExpiresAt;
            if (session.HasTokens) HiggsfieldStore.Save(session);
            return session.AccessToken;
        }
        catch (AiException error) when (error.Status is 400 or 401 or 403)
        {
            // Recusa definitiva do servidor (refresh token vencido ou revogado): so aqui a sessao guardada cai.
            HiggsfieldStore.Clear();
            throw new AiException("A conexao com a sua conta Higgsfield expirou. Abra \"Configurar IA\" e conecte de novo.", error.Status);
        }
        catch (AiException error)
        {
            // Servidor fora do ar, limite de pedidos ou resposta estranha: o token guardado continua valendo.
            throw new AiException("A Higgsfield nao conseguiu renovar a sua sessao agora. Tente de novo em instantes.", error.Status);
        }
    }

    private static async Task<Tokens> TokenRequestAsync(FormUrlEncodedContent content, CancellationToken cancel)
    {
        using var response = await Http.PostAsync(Authority + "/oauth/token", content, cancel).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
        JsonNode? node = null;
        try { node = JsonNode.Parse(text); } catch (JsonException) { }
        if (!response.IsSuccessStatusCode)
        {
            var error = node?["error"]?.ToString() ?? text;
            var detail = node?["error_description"]?.ToString();
            throw new AiException("A Higgsfield recusou o login (" + Redactor.Shorten(error + (string.IsNullOrWhiteSpace(detail) ? "" : ": " + detail), 200) + ").", (int)response.StatusCode);
        }
        var access = node?["access_token"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(access)) throw new AiException("A Higgsfield nao devolveu o token de acesso.");
        var refresh = node?["refresh_token"]?.GetValue<string>() ?? "";
        var seconds = node?["expires_in"]?.GetValue<int>() ?? 3600;
        return new Tokens(access, refresh, DateTimeOffset.UtcNow.AddSeconds(seconds));
    }

    private static async Task FillProfileAsync(HiggsfieldSession session, CancellationToken cancel)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Authority + "/oauth/userinfo");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", session.AccessToken);
            using var response = await Http.SendAsync(request, cancel).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return;
            var node = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false));
            session.Email = node?["email"]?.GetValue<string>() ?? "";
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            // O nome da conta e so enfeite: sem ele o login continua valendo.
        }
    }

    private static async Task<JsonNode?> PostJsonAsync(string url, JsonObject body, CancellationToken cancel)
    {
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await Http.PostAsync(url, content, cancel).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new AiException($"A Higgsfield respondeu {(int)response.StatusCode} no login: {Redactor.Shorten(text, 300)}");
        try { return JsonNode.Parse(text); }
        catch (JsonException) { throw new AiException("A Higgsfield devolveu uma resposta invalida no login."); }
    }

    private static string Describe(string error, Dictionary<string, string> values) =>
        values.TryGetValue("error_description", out var detail) && !string.IsNullOrWhiteSpace(detail) ? detail : error;
}

/// <summary>Fonte de token para o cliente MCP (renova sozinha, inclusive quando o servidor responde 401).</summary>
public sealed class HiggsfieldTokens : IMcpTokenSource
{
    public Task<string> TokenAsync(bool forceRefresh, CancellationToken cancel) => HiggsfieldAuth.TokenAsync(forceRefresh, cancel);
}

/// <summary>Quem entrega o Bearer para o transporte MCP.</summary>
public interface IMcpTokenSource
{
    Task<string> TokenAsync(bool forceRefresh, CancellationToken cancel);
}
