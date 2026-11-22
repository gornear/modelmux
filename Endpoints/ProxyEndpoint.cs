using System.Text;
using System.Text.Json;
using modelmux.Models;
using modelmux.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace modelmux.Endpoints;

public static class ProxyEndpoint
{
    /// <summary>
    /// Catch-all proxy endpoint for /v1/{**path}
    /// Extracts model from the request body, resolves the route, and proxies to upstream.
    /// </summary>
    public static async Task HandleProxyAsync(
        HttpContext context,
        RouterService router,
        ProxyService proxy,
        ILogger logger,
        bool exposeUpstreamErrors = true)
    {
        // path = "chat/completions" (the **path captured from /v1/{**path})
        // We reconstruct the full OpenAI path: /v1/chat/completions
        var capturedPath = context.Request.RouteValues["path"]?.ToString() ?? string.Empty;
        var path = "/v1/" + capturedPath.TrimStart('/');

        // Extract model from request body
        string? model = null;
        string bodyText = string.Empty;
        if (context.Request.Method.Equals("POST", StringComparison.OrdinalIgnoreCase) &&
            context.Request.ContentLength > 0)
        {
            // We need to read the body to extract the model, then rewind for forwarding
            context.Request.EnableBuffering();

            // Read the ENTIRE body (a single BodyReader.ReadAsync() is not guaranteed to
            // return the full body for large payloads — e.g. multi-turn history with
            // inlined base64 images can exceed the pipe buffer and arrive truncated,
            // which would break capability detection and model extraction).
            using var bodyMs = new MemoryStream();
            await context.Request.Body.CopyToAsync(bodyMs);
            bodyMs.Position = 0;

            if (bodyMs.Length > 0)
            {
                bodyText = Encoding.UTF8.GetString(bodyMs.ToArray());
                context.Request.Body.Position = 0; // Rewind for forwarding

                // Quick manual extraction of "model" field to avoid full deserialization
                model = ExtractJsonField(bodyText, "model");
            }
            else
            {
                context.Request.Body.Position = 0;
            }
        }
        else
        {
            // GET /models might not have a body, but we still need model
            // Try query string
            model = context.Request.Query["model"].FirstOrDefault();
        }

        if (string.IsNullOrEmpty(model))
        {
            context.Response.StatusCode = 400;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(
                "{\"error\":{\"message\":\"Model parameter is required\",\"type\":\"bad_request\"}}");
            return;
        }

        // Detect required capabilities (image/audio) from path and request body.
        // Only image/audio participate in filtering; text is always supported.
        // The dialog protocol decides which body field carries the conversation and
        // whether a model's apiMode makes it eligible at all.
        var requestProtocol = DetectRequestProtocol(path);
        var requiredCapabilities = DetectRequiredCapabilities(path, bodyText, requestProtocol);

        // Resolve route chain (filtered by capability + protocol + health)
        var routes = router.ResolveRoute(model, out var protocolRejected, requiredCapabilities, requestProtocol);
        if (routes.Count == 0)
        {
            context.Response.StatusCode = 502;
            context.Response.ContentType = "application/json";

            // Only report a protocol error when the protocol filter actually discarded a
            // candidate. A model that matched the protocol but lacked the capability is a
            // capability problem, and blaming its protocol would send the operator down the
            // wrong path.
            if (protocolRejected)
            {
                await context.Response.WriteAsync(
                    $"{{\"error\":{{\"message\":\"No route for model '{model}' supports protocol '{requestProtocol}'\",\"type\":\"protocol_unsupported\"}}}}");
            }
            else if (requiredCapabilities != null && requiredCapabilities.Count > 0)
            {
                var capsList = string.Join(",", requiredCapabilities);
                await context.Response.WriteAsync(
                    $"{{\"error\":{{\"message\":\"No healthy model supporting '{capsList}' found for model '{model}'\",\"type\":\"capability_unavailable\"}}}}");
            }
            else
            {
                await context.Response.WriteAsync(
                    $"{{\"error\":{{\"message\":\"No healthy routes found for model '{model}'\",\"type\":\"no_route\"}}}}");
            }
            return;
        }

        // Rewind body stream so each retry attempt reads from start
        if (context.Request.Body.CanSeek)
            context.Request.Body.Position = 0;

        // Try each route in the chain
        var ct = context.RequestAborted;
        var failures = new List<AttemptFailure>();
        for (int i = 0; i < routes.Count; i++)
        {
            var route = routes[i];
            // Compute the final upstream URL (deduplicates any /v1 prefix overlap) so the
            // log matches what is actually requested.
            var upstreamUrl = ProxyService.BuildUpstreamUrl(route.BaseUrl, path);
            logger.LogInformation(
                "Routing request: model={ClientModel} -> target={TargetModel} @ {UpstreamUrl}",
                model, route.UpstreamModelName, upstreamUrl);

            var (upstreamResponse, failure) = await proxy.ForwardAsync(
                route.BaseUrl,
                route.ApiKey,
                path,
                route.UpstreamModelName,
                context.Request,
                route.DefaultParams,
                route.Headers,
                ct);

            if (upstreamResponse != null)
            {
                // Success — stream the response back
                await proxy.StreamResponseAsync(upstreamResponse, context.Response, ct);
                logger.LogInformation(
                    "Completed: model={ClientModel} via {TargetModel} (status={Status})",
                    model, route.ModelName, (int)upstreamResponse.StatusCode);
                return;
            }

            // Failed — record the upstream error and try next fallback
            if (failure != null)
            {
                failures.Add(failure with { Model = route.ModelName });
            }
            logger.LogWarning(
                "Route {Index}/{Total} failed: {TargetModel}, trying next fallback...",
                i + 1, routes.Count, route.ModelName);
        }

        // All routes failed — report what each upstream actually said.
        context.Response.StatusCode = 502;
        context.Response.ContentType = "application/json";
        await WriteAllRoutesFailedAsync(
            context.Response, model, failures, exposeUpstreamErrors);
    }

    /// <summary>
    /// Write the final "all routes failed" error response. Keeps the original
    /// error.message / error.type shape for backward compatibility and appends an
    /// "attempts" array when upstream error exposure is enabled.
    /// AOT-safe: Utf8JsonWriter only, no reflection.
    /// </summary>
    private static async Task WriteAllRoutesFailedAsync(
        HttpResponse response,
        string model,
        List<AttemptFailure> failures,
        bool exposeUpstreamErrors)
    {
        const int MaxAttempts = 10;

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("error");
            writer.WriteStartObject();
            writer.WriteString("message", $"All routes exhausted for model '{model}'");
            writer.WriteString("type", "all_routes_failed");

            if (exposeUpstreamErrors && failures.Count > 0)
            {
                writer.WritePropertyName("attempts");
                writer.WriteStartArray();
                foreach (var f in failures.Take(MaxAttempts))
                {
                    writer.WriteStartObject();
                    writer.WriteString("model", f.Model);
                    if (f.Status.HasValue)
                        writer.WriteNumber("status", f.Status.Value);
                    else
                        writer.WriteNull("status");

                    writer.WritePropertyName("upstream_error");
                    writer.WriteStartObject();
                    if (f.ErrorMessage != null)
                        writer.WriteString("message", f.ErrorMessage);
                    if (f.ErrorCode != null)
                        writer.WriteString("code", f.ErrorCode);
                    if (f.Raw != null)
                        writer.WriteString("raw", f.Raw);
                    writer.WriteEndObject();

                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        await response.Body.WriteAsync(ms.ToArray());
    }

    /// <summary>
    /// Health check endpoint
    /// </summary>
    public static async Task HandleHealthAsync(HttpContext context)
    {
        context.Response.StatusCode = 200;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync("{\"status\":\"ok\"}");
    }

    /// <summary>
    /// List models endpoint — returns all models from config.json
    /// </summary>
    public static async Task HandleModelsAsync(
        HttpContext context,
        ConfigReloadService configReload)
    {
        var config = configReload.Config;
        var modelList = new ListModelsResponse();

        if (config.Models != null)
        {
            foreach (var kvp in config.Models)
            {
                modelList.Data.Add(new ModelInfo
                {
                    Id = kvp.Key,
                    Object = "model",
                    Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    OwnedBy = "modelmux"
                });
            }
        }

        context.Response.StatusCode = 200;
        context.Response.ContentType = "application/json";
        var json = JsonSerializer.Serialize(modelList, ListModelsJsonContext.Default.ListModelsResponse);
        await context.Response.WriteAsync(json);
    }

    /// <summary>
    /// Detect the dialog protocol a request uses from its path. Only
    /// /v1/chat/completions and /v1/responses are dialog endpoints; any other path
    /// (embeddings, images, audio, ...) returns null, meaning apiMode is irrelevant
    /// to it and the request passes through untouched.
    /// Tolerance: a trailing slash and any letter case are accepted.
    /// </summary>
    private static string? DetectRequestProtocol(string path)
    {
        var trimmed = path.TrimEnd('/');

        if (trimmed.Equals("/v1/chat/completions", StringComparison.OrdinalIgnoreCase))
            return ApiModes.ChatCompletions;

        if (trimmed.Equals("/v1/responses", StringComparison.OrdinalIgnoreCase))
            return ApiModes.Responses;

        return null;
    }

    /// <summary>
    /// Detect the required model capabilities (image/audio) from the request path
    /// and body content. Returns an empty set when only text is required.
    ///
    /// The WHOLE body is scanned, not just the last message: historical multimodal
    /// content is forwarded to the upstream verbatim (ModelMux never rewrites the
    /// body), so every image/audio block in the conversation demands that the target
    /// model be able to interpret it.
    ///
    /// The scanned field depends on the request protocol: chat-completions carries
    /// history in `messages[]`, responses carries it in `input`.
    ///
    /// Detection also requires the multimodal block's payload (url) to be NON-EMPTY.
    /// Some agents (e.g. hermes-agent) routinely emit an empty image_url part in every
    /// turn even for pure-text requests; such empty blocks must NOT mark the request
    /// as image/audio. This is enforced by real JSON parsing confined to the message
    /// content — tools schemas and other body fields are never scanned.
    /// </summary>
    private static HashSet<string>? DetectRequiredCapabilities(
        string path, string bodyText, string? requestProtocol)
    {
        var caps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Path-based detection (the request's own target path, no historical semantics)
        if (path.Contains("/audio/", StringComparison.OrdinalIgnoreCase))
            caps.Add("AUDIO");
        if (path.Contains("/images/", StringComparison.OrdinalIgnoreCase))
            caps.Add("IMAGE");

        // Body-based detection: the whole conversation, and only NON-EMPTY blocks count.
        DetectMultimodalCapabilities(bodyText, requestProtocol, caps);

        // Return null when no extra capability is required, so RouterService
        // skips the capability filter entirely (zero behavior change for text-only).
        return caps.Count > 0 ? caps : null;
    }

    /// <summary>
    /// Scan the entire request body and add IMAGE/AUDIO to <paramref name="caps"/> when
    /// any non-empty multimodal block is present. Runs entirely inside the JsonDocument's
    /// lifetime (JsonElement values cannot outlive it).
    /// AOT-safe: uses JsonDocument only, no reflection. Best-effort: never throws.
    /// </summary>
    private static void DetectMultimodalCapabilities(
        string bodyText, string? requestProtocol, HashSet<string> caps)
    {
        if (string.IsNullOrEmpty(bodyText))
            return;

        try
        {
            using var doc = JsonDocument.Parse(bodyText);
            var root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
                return;

            if (requestProtocol == ApiModes.Responses)
                ScanResponsesInput(root, caps);
            else
                ScanChatMessages(root, caps);
        }
        catch
        {
            // best-effort: never break routing on parse errors
        }
    }

    /// <summary>
    /// Scan every message in `messages[]` (chat-completions body shape).
    /// </summary>
    private static void ScanChatMessages(JsonElement root, HashSet<string> caps)
    {
        if (!root.TryGetProperty("messages", out var messages) ||
            messages.ValueKind != JsonValueKind.Array)
            return;

        foreach (var msg in messages.EnumerateArray())
        {
            if (msg.ValueKind == JsonValueKind.Object &&
                msg.TryGetProperty("content", out var content))
                ScanContentElement(content, caps);
        }
    }

    /// <summary>
    /// Scan the `input` field (responses body shape). `input` is either a plain string
    /// (text only, nothing to scan) or an array of items, each of which may itself be a
    /// multimodal part or carry a nested `content` array.
    /// </summary>
    private static void ScanResponsesInput(JsonElement root, HashSet<string> caps)
    {
        if (!root.TryGetProperty("input", out var input) ||
            input.ValueKind != JsonValueKind.Array)
            return; // string / missing / null → plain text, no multimodal content

        foreach (var item in input.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            // Item is itself a multimodal part (e.g. {"type":"input_image",...})
            if (IsNonEmptyImageBlock(item))
                caps.Add("IMAGE");
            else if (IsNonEmptyAudioBlock(item))
                caps.Add("AUDIO");

            // ...or it wraps a content array (e.g. {"role":"user","content":[...]})
            if (item.TryGetProperty("content", out var content))
                ScanContentElement(content, caps);
        }
    }

    /// <summary>
    /// Scan one `content` value: an array of parts is inspected part by part; a plain
    /// string (or anything else) is text-only and yields no capability.
    /// </summary>
    private static void ScanContentElement(JsonElement content, HashSet<string> caps)
    {
        if (content.ValueKind != JsonValueKind.Array)
            return;

        foreach (var block in content.EnumerateArray())
        {
            if (IsNonEmptyImageBlock(block))
                caps.Add("IMAGE");
            else if (IsNonEmptyAudioBlock(block))
                caps.Add("AUDIO");
        }
    }

    /// <summary>
    /// True when a content block is an image part carrying a NON-EMPTY payload.
    /// Accepts the chat shape (`image_url` / `input_image` parts whose payload sits in a
    /// same-named nested object) AND the responses item shape, where the part is typed
    /// `input_image` but its payload lives under `image_url`. The two do not share a key
    /// name, so both spellings are checked explicitly.
    /// An empty url (null, "", or an empty base64 data URI such as
    /// "data:image/png;base64,") is treated as absent.
    /// </summary>
    internal static bool IsNonEmptyImageBlock(JsonElement block)
    {
        return IsNonEmptyMultimodalBlock(block, ImagePayloadKeys);
    }

    /// <summary>
    /// True when a content block is an audio part carrying a NON-EMPTY payload.
    /// Same payload-key caveat as <see cref="IsNonEmptyImageBlock"/>.
    /// </summary>
    internal static bool IsNonEmptyAudioBlock(JsonElement block)
    {
        return IsNonEmptyMultimodalBlock(block, AudioPayloadKeys);
    }

    /// <summary>
    /// Payload keys to try for a given part type. The responses API types a part
    /// `input_image` / `input_audio` while the payload key stays `image_url` / `audio_url`,
    /// so the type name alone is not a reliable lookup key.
    /// </summary>
    private static readonly string[] ImagePayloadKeys = ["input_image", "image_url"];
    private static readonly string[] AudioPayloadKeys = ["input_audio", "audio_url"];

    /// <summary>
    /// Shared helper: true when the block carries a non-empty payload under one of
    /// <paramref name="payloadKeys"/>. The array doubles as the set of accepted type names
    /// and as the candidate payload keys: a responses item is typed `input_image` yet
    /// stores its url under `image_url`, so both spellings must be tried for either role.
    /// </summary>
    private static bool IsNonEmptyMultimodalBlock(JsonElement block, string[] payloadKeys)
    {
        if (block.ValueKind != JsonValueKind.Object)
            return false;

        if (!block.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
            return false;

        var t = type.GetString();
        var matched = false;
        foreach (var name in payloadKeys)
        {
            if (string.Equals(t, name, StringComparison.OrdinalIgnoreCase))
            {
                matched = true;
                break;
            }
        }
        if (!matched)
            return false;

        // The payload key is not always the part's type name: a responses item is typed
        // `input_image` but carries its payload under `image_url`. Try both spellings.
        foreach (var key in payloadKeys)
        {
            if (!block.TryGetProperty(key, out var payload))
                continue;

            if (payload.ValueKind == JsonValueKind.Object &&
                payload.TryGetProperty("url", out var url))
            {
                return IsNonEmptyUrl(url);
            }
            // Some clients inline the url directly at the payload key.
            if (payload.ValueKind == JsonValueKind.String)
            {
                return IsNonEmptyUrl(payload);
            }
        }

        return false;
    }

    /// <summary>
    /// True when the url payload is a non-empty string that is not an empty base64
    /// data URI (e.g. "data:image/png;base64," with no data after the comma).
    /// </summary>
    internal static bool IsNonEmptyUrl(JsonElement url)
    {
        if (url.ValueKind != JsonValueKind.String)
            return false;

        var s = url.GetString();
        if (string.IsNullOrWhiteSpace(s))
            return false;

        // Empty base64 data URI: "data:...;base64," with nothing after the comma.
        var comma = s.LastIndexOf(',');
        if (s.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0)
        {
            if (comma == s.Length - 1)
                return false; // no base64 payload
        }

        return true;
    }

    /// <summary>
    /// Extract a simple string field value from a JSON string.
    /// Handles: "model": "gpt-4o" and "model":"gpt-4o"
    /// </summary>
    private static string? ExtractJsonField(string json, string fieldName)
    {
        var search = $"\"{fieldName}\"";
        var idx = json.IndexOf(search, StringComparison.Ordinal);
        if (idx < 0) return null;

        idx += search.Length;
        // Skip whitespace and colon
        while (idx < json.Length && (json[idx] == ' ' || json[idx] == ':'))
        {
            idx++;
            // Also skip \r\n\t
            if (idx < json.Length && (json[idx] == '\r' || json[idx] == '\n' || json[idx] == '\t'))
                idx++;
        }

        if (idx >= json.Length) return null;

        // Expect opening quote
        if (json[idx] != '"') return null;
        idx++;

        // Read until closing unescaped quote
        var end = idx;
        while (end < json.Length)
        {
            if (json[end] == '\\')
            {
                end += 2; // skip escaped char
                continue;
            }
            if (json[end] == '"')
                break;
            end++;
        }

        if (end > idx)
            return json[idx..end];

        return null;
    }
}