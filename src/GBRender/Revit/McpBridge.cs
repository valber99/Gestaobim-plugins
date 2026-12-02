using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Gestaobim.Ai;
using Gestaobim.Ai.Higgsfield;
using Gestaobim.Ai.Revit;
using Gestaobim.Render.Core;
using Gestaobim.Render.UI;

namespace Gestaobim.Render.Revit;

/// <summary>
/// Ponte HTTP local (somente 127.0.0.1 + token Bearer por sessao) para o servidor MCP controlar e testar o GB Render
/// dentro de um Revit aberto. Fica DESLIGADA por padrao; ativa apenas quando GB_RENDER_MCP=1 ou GB_RENDER_MCP_PORT>0.
/// </summary>
internal static class McpBridge
{
    public const string EnvEnable = "GB_RENDER_MCP";
    public const string EnvPort = "GB_RENDER_MCP_PORT";

    private static HttpListener? _listener;
    private static CancellationTokenSource? _cts;
    private static string _token = "";
    private static string _infoPath = "";

    private static ExtractedScene? _lastScene;
    private static RenderPasses? _lastPasses;
    private static GeneratedRender? _lastRender;
    private static RenderQuality _lastQuality = RenderQuality.TwoK;
    private static string _lastFolder = "";

    public static void Attach(UIControlledApplication ui)
    {
        var enabled = string.Equals(Environment.GetEnvironmentVariable(EnvEnable), "1", StringComparison.OrdinalIgnoreCase)
                      || string.Equals(Environment.GetEnvironmentVariable(EnvEnable), "true", StringComparison.OrdinalIgnoreCase);
        var portText = Environment.GetEnvironmentVariable(EnvPort);
        var hasPort = int.TryParse(portText, out var port) && port is > 0 and <= 65535;
        if (!enabled && !hasPort) return;

        ui.ControlledApplication.ApplicationInitialized += (_, _) =>
        {
            try
            {
                RevitDispatcher.Ensure();
                Start(hasPort ? port : PickFreePort());
            }
            catch (Exception)
            {
            }
        };
    }

    public static void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        try { _listener?.Close(); } catch { }
        _listener = null;
        try { if (!string.IsNullOrEmpty(_infoPath) && File.Exists(_infoPath)) File.Delete(_infoPath); } catch { }
    }

    private static int PickFreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }

    private static void Start(int port)
    {
        _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var baseUrl = $"http://127.0.0.1:{port}/";
        _listener = new HttpListener();
        _listener.Prefixes.Add(baseUrl);
        _listener.Start();

        GbAiPaths.EnsurePrivate(GbAiPaths.RunDir);
        _infoPath = Path.Combine(GbAiPaths.RunDir, "gbrender-mcp.json");
        var info = new JsonObject
        {
            ["url"] = baseUrl.TrimEnd('/'),
            ["token"] = _token,
            ["pid"] = Environment.ProcessId,
            ["started_at"] = DateTimeOffset.Now.ToString("O"),
        };
        File.WriteAllText(_infoPath, info.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        _cts = new CancellationTokenSource();
        _ = Task.Run(() => LoopAsync(_cts.Token));
    }

    private static async Task LoopAsync(CancellationToken cancel)
    {
        while (!cancel.IsCancellationRequested && _listener is { IsListening: true })
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception) { return; }
            _ = Task.Run(() => HandleAsync(ctx, cancel), cancel);
        }
    }

    private static async Task HandleAsync(HttpListenerContext ctx, CancellationToken cancel)
    {
        try
        {
            var auth = ctx.Request.Headers["Authorization"];
            if (!string.Equals(auth, "Bearer " + _token, StringComparison.Ordinal))
            {
                await WriteJsonAsync(ctx, 401, new JsonObject { ["error"] = "unauthorized" }).ConfigureAwait(false);
                return;
            }

            var path = ctx.Request.Url?.AbsolutePath ?? "/";
            var bodyText = "";
            if (ctx.Request.HasEntityBody)
            {
                using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                bodyText = await reader.ReadToEndAsync(cancel).ConfigureAwait(false);
            }
            var req = string.IsNullOrWhiteSpace(bodyText) ? new JsonObject() : (JsonNode.Parse(bodyText) as JsonObject ?? new JsonObject());

            JsonObject response = path switch
            {
                "/status" => await HandleStatusAsync(cancel).ConfigureAwait(false),
                "/models" => await HandleModelsAsync(cancel).ConfigureAwait(false),
                "/extract" => await HandleExtractAsync(req, cancel).ConfigureAwait(false),
                "/render" => await HandleRenderAsync(req, cancel).ConfigureAwait(false),
                "/edit" => await HandleEditAsync(req, cancel).ConfigureAwait(false),
                "/select" => await HandleSelectAsync(req, cancel).ConfigureAwait(false),
                "/open-window" => await HandleOpenWindowAsync(cancel).ConfigureAwait(false),
                _ => throw new InvalidOperationException($"Rota desconhecida: {path}"),
            };
            await WriteJsonAsync(ctx, 200, response).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            await WriteJsonAsync(ctx, 500, new JsonObject
            {
                ["error"] = error.Message,
                ["type"] = error.GetType().Name,
            }).ConfigureAwait(false);
        }
    }

    private static Task<T> OnRevitAsync<T>(Func<UIApplication, T> work, CancellationToken cancel)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = cancel.Register(() => tcs.TrySetCanceled(cancel));
        RevitDispatcher.Post(app =>
        {
            try { tcs.TrySetResult(work(app)); }
            catch (Exception error) { tcs.TrySetException(error); }
        });
        return tcs.Task;
    }

    private static async Task<JsonObject> HandleStatusAsync(CancellationToken cancel)
    {
        var settings = AiSettings.Load();
        var revit = await OnRevitAsync(app =>
        {
            var uiDoc = app.ActiveUIDocument;
            var doc = uiDoc?.Document;
            var view = uiDoc?.ActiveView;
            return new JsonObject
            {
                ["document"] = doc?.Title,
                ["is_family"] = doc?.IsFamilyDocument ?? false,
                ["active_view"] = view?.Name,
                ["is_3d_view"] = view is View3D,
                ["is_perspective"] = (view as View3D)?.IsPerspective ?? false,
            };
        }, cancel).ConfigureAwait(false);

        return new JsonObject
        {
            ["ok"] = true,
            ["revit"] = revit,
            ["settings"] = new JsonObject
            {
                ["image_provider"] = settings.ImageProvider,
                ["image_model"] = settings.ImageModel,
                ["openai_image_model"] = settings.OpenAiImageModel,
                ["higgsfield_model"] = settings.HiggsfieldModel,
                ["oauth_accounts"] = new JsonArray(OAuthLogin.ConnectedAccounts().Select(a => JsonValue.Create(a)).ToArray()),
                ["api_key_providers"] = new JsonArray(settings.ProviderKeys().Select(k => JsonValue.Create(AiSettings.ProviderDisplayName(k.Provider))).ToArray()),
                ["higgsfield_connected"] = HiggsfieldAuth.IsConnected,
            },
            ["state"] = new JsonObject
            {
                ["has_passes"] = _lastPasses is not null,
                ["has_render"] = _lastRender is not null,
                ["last_render_path"] = _lastRender?.ImagePath,
                ["last_folder"] = _lastFolder,
            },
        };
    }

    private static async Task<JsonObject> HandleModelsAsync(CancellationToken cancel)
    {
        var settings = AiSettings.Load();
        var gatewayArr = new JsonArray();
        var openAiArr = new JsonArray();
        var higgsArr = new JsonArray();

        try
        {
            if (OAuthLogin.ConnectedAccounts().Count > 0 || settings.ProviderKeys().Count > 0)
            {
                var endpoint = await GatewayHost.EnsureStartedAsync(settings.ProviderKeys(), cancel).ConfigureAwait(false);
                using var client = new AiClient(endpoint);
                foreach (var m in (await client.ListModelsAsync(cancel).ConfigureAwait(false)).Where(AiSettings.IsImageModelName))
                    gatewayArr.Add(m);
            }
        }
        catch (Exception) { }

        if (settings.Keys.TryGetValue("codex", out var oaKey) && !string.IsNullOrWhiteSpace(oaKey))
        {
            try
            {
                using var oa = new AiClient("https://api.openai.com", oaKey.Trim(), TimeSpan.FromSeconds(15), sendGoogleKeyHeader: false);
                foreach (var m in (await oa.ListModelsAsync(cancel).ConfigureAwait(false)).Where(AiClient.IsOpenAiImageModel))
                    openAiArr.Add(m);
            }
            catch (Exception) { }
        }

        if (HiggsfieldAuth.IsConnected)
        {
            foreach (var m in HiggsfieldClient.KnownImageModels) higgsArr.Add(m);
        }

        return new JsonObject
        {
            ["gateway_image_models"] = gatewayArr,
            ["openai_direct_models"] = openAiArr,
            ["higgsfield_models"] = higgsArr,
        };
    }

    private static async Task<JsonObject> HandleExtractAsync(JsonObject req, CancellationToken cancel)
    {
        var quality = ParseQuality(req["quality"]?.GetValue<string>());
        var prompt = req["prompt"]?.GetValue<string>() ?? "Render fotorrealista editorial, luz natural rasante.";
        var env = req["environment"]?.GetValue<string>() ?? "";
        var model = req["model"]?.GetValue<string>();
        var writePasses = req["write_passes"]?.GetValue<bool>() ?? true;
        var outFolder = req["folder"]?.GetValue<string>();

        var (scene, projectName) = await OnRevitAsync(app =>
        {
            var uiDoc = app.ActiveUIDocument ?? throw new InvalidOperationException("Nenhum projeto aberto no Revit.");
            if (uiDoc.ActiveView is not View3D view) throw new InvalidOperationException("Abra uma vista 3D no Revit.");
            var uiView = uiDoc.GetOpenUIViews().FirstOrDefault(v => v.ViewId == view.Id);
            return (SceneExtractor.Extract(uiDoc.Document, view, uiView), uiDoc.Document.Title);
        }, cancel).ConfigureAwait(false);

        var options = new ManifestOptions
        {
            UserPrompt = prompt,
            TargetEnvironment = env,
            BackgroundMode = "replace_exterior_only",
            Swatches = scene.Swatches,
        };
        var passes = await Task.Run(() => RenderJob.BuildPasses(scene.Scene, scene.Camera, quality, scene.Meta, options, model), cancel).ConfigureAwait(false);
        _lastScene = scene;
        _lastPasses = passes;
        _lastQuality = quality;
        _lastFolder = string.IsNullOrWhiteSpace(outFolder)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "GestaoBIM", "Render", $"mcp-{DateTime.Now:yyyyMMdd-HHmmss}")
            : outFolder!;

        string? zipPath = null;
        if (writePasses)
            zipPath = await Task.Run(() => RenderJob.WritePasses(passes, _lastFolder), cancel).ConfigureAwait(false);

        var objects = new JsonArray();
        foreach (var o in passes.Manifest.Manifest["scene_objects"]!.AsArray().OfType<JsonObject>()
                     .OrderByDescending(o => o["coverage"]!.GetValue<double>()).Take(25))
        {
            objects.Add(new JsonObject
            {
                ["id"] = o["id"]?.ToString(),
                ["family_type"] = o["family_type"]?.ToString(),
                ["category"] = o["category"]?.ToString(),
                ["coverage"] = Math.Round(o["coverage"]!.GetValue<double>(), 4),
                ["element_ids"] = o["element_ids"]?.DeepClone(),
            });
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["project"] = projectName,
            ["view"] = scene.ViewName,
            ["width"] = passes.Width,
            ["height"] = passes.Height,
            ["aspect_ratio"] = RenderJob.SupportedAspectRatio((double)passes.Width / passes.Height, model),
            ["object_count"] = passes.Manifest.ObjectCount,
            ["folder"] = _lastFolder,
            ["bundle_zip"] = zipPath,
            ["top_objects"] = objects,
        };
    }

    private static async Task<JsonObject> HandleRenderAsync(JsonObject req, CancellationToken cancel)
    {
        var provider = req["provider"]?.GetValue<string>();
        var modelReq = req["model"]?.GetValue<string>();
        var quality = ParseQuality(req["quality"]?.GetValue<string>());
        if (_lastPasses is null || req["reextract"]?.GetValue<bool>() == true)
            await HandleExtractAsync(req, cancel).ConfigureAwait(false);

        var folder = req["folder"]?.GetValue<string>() is { Length: > 0 } f ? f : _lastFolder;
        using var connection = await AiService.ConnectAsync(cancel, provider, modelReq).ConfigureAwait(false);
        var model = connection.ImageModel;
        if (string.IsNullOrWhiteSpace(model)) throw new AiException("Nenhum modelo de imagem disponível.");
        var render = await RenderJob.GenerateAsync(connection.Client, model, _lastPasses!, quality, folder, token: connection.ClientToken, cancel: cancel).ConfigureAwait(false);
        _lastRender = render;
        _lastFolder = folder;
        return new JsonObject
        {
            ["ok"] = true,
            ["model"] = model,
            ["image_path"] = render.ImagePath,
            ["report_path"] = render.ReportPath,
            ["mime"] = render.Mime,
            ["duration_seconds"] = render.Report.DurationSeconds,
            ["width"] = render.Report.Width,
            ["height"] = render.Report.Height,
        };
    }

    private static async Task<JsonObject> HandleEditAsync(JsonObject req, CancellationToken cancel)
    {
        if (_lastPasses is null || _lastRender is null)
            throw new InvalidOperationException("Execute /render antes de /edit.");
        var instruction = req["instruction"]?.GetValue<string>() ?? throw new InvalidOperationException("Informe 'instruction'.");
        var provider = req["provider"]?.GetValue<string>();
        var modelReq = req["model"]?.GetValue<string>();
        var folder = req["folder"]?.GetValue<string>() is { Length: > 0 } f ? f : _lastFolder;

        var ids = new List<long>();
        if (req["element_ids"] is JsonArray arr)
            ids.AddRange(arr.Select(n => n!.GetValue<long>()));
        var description = req["description"]?.GetValue<string>() ?? "objeto";
        if (ids.Count == 0)
        {
            var index = req["object_index"]?.GetValue<int>() ?? 0;
            var obj = _lastPasses.Manifest.Manifest["scene_objects"]!.AsArray().OfType<JsonObject>()
                .OrderByDescending(o => o["coverage"]!.GetValue<double>()).ElementAt(index);
            description = obj["family_type"]?.ToString() ?? obj["category"]?.ToString() ?? "objeto";
            if (obj["element_ids"] is JsonArray many) ids.AddRange(many.Select(n => n!.GetValue<long>()));
            else ids.Add(long.Parse(obj["id"]!.ToString().Replace("elem_", "")));
        }

        using var connection = await AiService.ConnectAsync(cancel, provider, modelReq).ConfigureAwait(false);
        var model = connection.ImageModel;
        var edited = await RenderJob.EditAsync(connection.Client, model, _lastPasses, _lastRender.Bytes, ids, instruction, description,
            _lastQuality, folder, null, token: connection.ClientToken, cancel: cancel, previousRenderMime: _lastRender.Mime).ConfigureAwait(false);
        _lastRender = edited.Render;
        return new JsonObject
        {
            ["ok"] = true,
            ["model"] = model,
            ["edited_object"] = description,
            ["image_path"] = edited.Render.ImagePath,
            ["report_path"] = edited.Render.ReportPath,
            ["duration_seconds"] = edited.Render.Report.DurationSeconds,
            ["check_ok"] = edited.Check?.Ok,
            ["changed_inside"] = edited.Check?.ChangedInside,
            ["changed_outside"] = edited.Check?.ChangedOutside,
            ["note"] = edited.Render.Report.Note,
        };
    }

    private static async Task<JsonObject> HandleSelectAsync(JsonObject req, CancellationToken cancel)
    {
        var ids = (req["element_ids"] as JsonArray)?.Select(n => n!.GetValue<long>()).ToList() ?? [];
        if (ids.Count == 0) throw new InvalidOperationException("Informe 'element_ids'.");
        var count = await OnRevitAsync(app =>
        {
            var uiDoc = app.ActiveUIDocument ?? throw new InvalidOperationException("Nenhum projeto aberto.");
            var elIds = ids.Where(id => id < 10_000_000_000L).Select(id => new ElementId(id)).Where(id => uiDoc.Document.GetElement(id) is not null).ToList();
            if (elIds.Count > 0)
            {
                uiDoc.Selection.SetElementIds(elIds);
                uiDoc.ShowElements(elIds);
            }
            return elIds.Count;
        }, cancel).ConfigureAwait(false);
        return new JsonObject { ["ok"] = true, ["selected_count"] = count };
    }

    private static async Task<JsonObject> HandleOpenWindowAsync(CancellationToken cancel)
    {
        await OnRevitAsync(app => { RenderFlow.Run(app); return true; }, cancel).ConfigureAwait(false);
        return new JsonObject { ["ok"] = true };
    }

    private static RenderQuality ParseQuality(string? text) => (text ?? "").ToUpperInvariant() switch
    {
        "1K" => RenderQuality.OneK,
        "4K" => RenderQuality.FourK,
        _ => RenderQuality.TwoK,
    };

    private static async Task WriteJsonAsync(HttpListenerContext ctx, int status, JsonObject body)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(body.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            ctx.Response.Close();
        }
        catch (Exception) { }
    }
}
