using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace modelmux.Models;

// --- Source Generator registrations ---
[JsonSerializable(typeof(RouterConfig))]
[JsonSerializable(typeof(EndpointGroup))]
[JsonSerializable(typeof(ProviderModel))]
[JsonSerializable(typeof(Dictionary<string, List<EndpointGroup>>))]
[JsonSerializable(typeof(List<EndpointGroup>))]
[JsonSerializable(typeof(List<ProviderModel>))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(List<string>))]
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true
)]
public partial class ConfigModelsJsonContext : JsonSerializerContext { }

// --- Config types ---

/// <summary>
/// 模型对话协议常量。一个模型只有一种出站协议，故非数组。
/// </summary>
public static class ApiModes
{
    public const string ChatCompletions = "chat-completions";
    public const string Responses = "responses";
}

/// <summary>
/// Root config object. JSON shape:
/// {
///   "local": [ { "baseUrl": "...", "apiKey": "...", "models": [...] } ],
///   "deepseek": [ { ... } ]
/// }
/// After deserialization, Flatten() builds the runtime Models dictionary.
/// </summary>
public class RouterConfig
{
    /// <summary>Flattened runtime model lookup (Provider/modelid → ModelEntry). Built by Flatten().</summary>
    public Dictionary<string, ModelEntry>? Models { get; set; }

    /// <summary>
    /// Flatten a providers dictionary into the Models dictionary.
    /// Each model gets keyed as "Provider/modelid".
    /// baseUrl and apiKey are inherited from EndpointGroup; fallback values are
    /// already in "Provider/modelid" format.
    /// </summary>
    public static RouterConfig Flatten(
        Dictionary<string, List<EndpointGroup>> providers,
        ILogger? logger = null)
    {
        var config = new RouterConfig
        {
            Models = new Dictionary<string, ModelEntry>(StringComparer.OrdinalIgnoreCase)
        };

        foreach (var (provider, groups) in providers)
        {
            foreach (var group in groups)
            {
                if (group.Models == null) continue;

                // 端点组级开关：关闭时整组模型都不注册。
                if (group.Enabled == false)
                {
                    logger?.LogInformation(
                        "Endpoint group under provider '{Provider}' is disabled (enabled: false); " +
                        "skipping {Count} model(s).",
                        provider, group.Models.Count);
                    continue;
                }

                foreach (var pm in group.Models)
                {
                    // 模型级开关：关闭时不注册任何公开名，但仍可被其它模型的 fallback
                    // 引用（引用到未注册的名字只会记一条 warning 并跳过）。
                    if (pm.Enabled == false)
                    {
                        logger?.LogInformation(
                            "Model '{Provider}/{ModelId}' is disabled (enabled: false); not registered.",
                            provider, pm.ModelId);
                        continue;
                    }

                    // Public-facing keys. When any alias is set, only the alias(es) are
                    // exposed; otherwise the modelid itself is the public name.
                    var aliases = pm.GetAliases();
                    var publicNames = aliases ?? new List<string> { pm.ModelId };

                    foreach (var publicName in publicNames)
                    {
                        var key = $"{provider}/{publicName}";

                        // Conflict tolerance: if another model already registered this
                        // public name within the same provider, keep the FIRST registration
                        // and skip the duplicate (with a warning).
                        if (config.Models.ContainsKey(key))
                        {
                            logger?.LogWarning(
                                "Duplicate public model name '{Key}' under provider '{Provider}'; " +
                                "keeping the first registration and skipping model '{ModelId}' after alias '{Alias}'.",
                                key, provider, pm.ModelId, string.Join(",", publicNames));
                            continue;
                        }

                        config.Models[key] = new ModelEntry
                        {
                            BaseUrl = group.BaseUrl,
                            ApiKey = group.ApiKey,
                            // Upstream model name: always use the real modelid, never the alias
                            UpstreamModelName = pm.ModelId,
                            ApiMode = NormalizeApiMode(pm.ApiMode, provider, pm.ModelId, logger),
                            // Copy every collection: ModelEntry is shared across all requests
                            // without copying, so it must not alias the deserialized config
                            // objects (which a future reload or caller could still touch).
                            DefaultParams = pm.DefaultParams == null
                                ? null
                                : new Dictionary<string, JsonElement>(pm.DefaultParams),
                            Headers = group.Headers == null
                                ? null
                                : new Dictionary<string, string>(group.Headers),
                            Fallback = pm.Fallback == null
                                ? null
                                : new List<string>(pm.Fallback),
                            Capabilities = NormalizeCapabilities(pm.Type)
                        };
                    }
                }
            }
        }

        return config;
    }

    /// <summary>
    /// Normalize a provider model's Type list into a capability set.
    /// Empty/null → ["text"]. Always includes "TEXT". Values are uppercased.
    /// Returns a fresh HashSet owned by the caller (never aliases the input).
    /// </summary>
    private static HashSet<string> NormalizeCapabilities(List<string>? type)
    {
        var caps = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "TEXT" };
        if (type != null)
        {
            foreach (var t in type)
            {
                if (!string.IsNullOrWhiteSpace(t))
                    caps.Add(t.Trim().ToUpperInvariant());
            }
        }
        return caps;
    }

    /// <summary>
    /// 规范化 apiMode。空/未填 → chat-completions；忽略大小写等于 "responses" → responses；
    /// 其它值 → chat-completions 并记 Warning（轻量路由不应因单字段拼错整体不可用）。
    /// </summary>
    private static string NormalizeApiMode(
        string? raw, string provider, string modelId, ILogger? logger)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return ApiModes.ChatCompletions;

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, ApiModes.Responses, StringComparison.OrdinalIgnoreCase))
            return ApiModes.Responses;

        if (string.Equals(trimmed, ApiModes.ChatCompletions, StringComparison.OrdinalIgnoreCase))
            return ApiModes.ChatCompletions;

        logger?.LogWarning(
            "Model '{Provider}/{ModelId}' has invalid apiMode '{Raw}'; " +
            "falling back to '{Default}'. Valid values: '{Chat}' | '{Resp}'.",
            provider, modelId, trimmed, ApiModes.ChatCompletions,
            ApiModes.ChatCompletions, ApiModes.Responses);

        return ApiModes.ChatCompletions;
    }
}

/// <summary>
/// One endpoint configuration group under a provider.
/// A provider may have multiple groups (e.g. different regions / deployments).
/// </summary>
public class EndpointGroup
{
    public string? BaseUrl { get; set; }
    public string? ApiKey { get; set; }
    /// <summary>
    /// Optional custom HTTP headers to inject into every upstream request
    /// for this provider. Values here are overridden by client-supplied
    /// headers of the same name.
    /// </summary>
    public Dictionary<string, string>? Headers { get; set; }
    public List<ProviderModel>? Models { get; set; }

    /// <summary>
    /// 端点组级开关。false 时该组下所有模型都不注册（等价于逐个模型写 enabled:false）。
    /// 缺省（null）视为开启。用于临时下线整个上游而不删除配置。
    /// </summary>
    public bool? Enabled { get; set; }
}

/// <summary>
/// A single model entry within an endpoint group.
/// Inherits baseUrl/apiKey from its parent EndpointGroup.
/// </summary>
public class ProviderModel
{
    public string ModelId { get; set; } = string.Empty;

    /// <summary>
    /// 该模型使用的对话协议，决定请求体形状（messages[] vs input）与端点。
    /// 仅 "responses" 与 "chat-completions"（默认）两种取值。
    /// 非数组：一个模型对 ModelMux 只有一种出站协议。
    /// ModelMux 不做协议转换，客户端协议与此不符时该模型会被直接跳过。
    /// </summary>
    public string? ApiMode { get; set; }
    /// <summary>
    /// Optional public-facing alias(es). When set, the model is exposed as "provider/alias"
    /// to clients and in /v1/models, but upstream requests still use ModelId.
    /// Useful for exposing the same physical model with different defaultParams
    /// (e.g. thinking vs non-thinking mode).
    ///
    /// Accepts a single string ("x") OR an array of strings (["x","y"]). When multiple
    /// aliases are given, every alias registers a distinct public key pointing to the
    /// same upstream model. When any alias is set, ModelId itself is NOT exposed except
    /// through an explicit alias name.
    ///
    /// Stored as JsonElement because System.Text.Json's source generator cannot bind both
    /// a scalar string and an array to a single strongly-typed property; normalization to
    /// a List&lt;string&gt; happens in Flatten() via <see cref="GetAliases"/>.
    /// </summary>
    public JsonElement? Alias { get; set; }

    /// <summary>
    /// Normalize the (possibly polymorphic) Alias into a List&lt;string&gt;, or null when
    /// no alias is configured. A scalar string becomes a single-element list; an array
    /// yields one entry per non-empty string element; any other value shape (object,
    /// number, etc.) is treated as "no alias" for resilience.
    /// </summary>
    public List<string>? GetAliases()
    {
        if (Alias == null)
            return null;

        var elem = Alias.Value;
        var result = new List<string>();

        switch (elem.ValueKind)
        {
            case JsonValueKind.String:
                var s = elem.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                    result.Add(s.Trim());
                break;

            case JsonValueKind.Array:
                foreach (var item in elem.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var t = item.GetString();
                        if (!string.IsNullOrWhiteSpace(t))
                            result.Add(t.Trim());
                    }
                }
                break;

            default:
                // Object / number / boolean / null → treat as unset.
                return null;
        }

        return result.Count > 0 ? result : null;
    }

    public Dictionary<string, JsonElement>? DefaultParams { get; set; }
    /// <summary>
    /// Custom HTTP headers inherited from the parent EndpointGroup.
    /// Injected into every upstream request for this model.
    /// </summary>
    public Dictionary<string, string>? Headers { get; set; }
    public List<string>? Fallback { get; set; }
    /// <summary>
    /// The capability set this model supports (e.g. ["text"], ["text","image"], ["text","image","audio"]).
    /// Defaults to ["text"] when omitted. Used for capability-based routing:
    /// a request requiring "image" or "audio" is only routed to a model whose
    /// Type contains that capability.
    /// </summary>
    public List<string>? Type { get; set; }

    /// <summary>
    /// 模型开关。false 时该模型不注册到运行时路由表：不出现在 /v1/models，
    /// 也不能作为主模型或 fallback 目标被选中。缺省（null）视为开启。
    /// 与删除配置的区别：保留全部字段，改回 true 即可恢复。
    /// </summary>
    public bool? Enabled { get; set; }
}
/// <summary>
/// Flattened runtime model entry.
///
/// IMMUTABLE BY DESIGN: this type is shared across all concurrent requests without
/// copying (see ConfigReloadService.Config). Every property is init-only and every
/// collection is exposed as a read-only interface, so a caller physically cannot
/// mutate live routing state. Flatten() must therefore build fresh collections
/// instead of aliasing the deserialized ProviderModel ones.
/// </summary>
public sealed record ModelEntry
{
    public string? BaseUrl { get; init; }
    public string? ApiKey { get; init; }

    /// <summary>规范化后的协议，取值恒为 "responses" 或 "chat-completions"。</summary>
    public string ApiMode { get; init; } = ApiModes.ChatCompletions;
    /// <summary>
    /// The model name sent to the upstream API. Defaults to the public-facing key
    /// if not set. Used when alias differs from the actual upstream model name.
    /// </summary>
    public string? UpstreamModelName { get; init; }
    /// <summary>
    /// Default parameters to inject into requests if not provided by the client.
    /// Supports any JSON value type (number, string, bool, object, array) via JsonElement.
    /// Read-only: the dictionary is a private copy owned by this entry.
    /// </summary>
    public IReadOnlyDictionary<string, JsonElement>? DefaultParams { get; init; }
    /// <summary>
    /// Custom HTTP headers inherited from the parent EndpointGroup.
    /// Injected into every upstream request for this model.
    /// Read-only: the dictionary is a private copy owned by this entry.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
    public IReadOnlyList<string>? Fallback { get; init; }
    /// <summary>
    /// Normalized capability set (uppercase, e.g. {"TEXT","IMAGE"}).
    /// Always contains at least "TEXT" (models without a Type default to text-only).
    /// Read-only: the set is a private copy owned by this entry.
    /// </summary>
    public IReadOnlySet<string> Capabilities { get; init; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "TEXT" };
}
