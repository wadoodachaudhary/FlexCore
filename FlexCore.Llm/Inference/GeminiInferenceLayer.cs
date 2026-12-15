using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Fx.ControlKit.Llm.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Fx.ControlKit.Llm.Inference;

public enum GeminiInferenceTier
{
    /// <summary>Automatically prefers Cloud Gemini API if an API key is configured, otherwise runs Local Gemini Mini (ollama:gemini-mini:latest / gemma3:1b / gemma4:e4b).</summary>
    AutoHybrid,
    /// <summary>Strictly runs locally on-device using downloaded Gemini Mini (ollama:gemini-mini:latest / gemma3:1b / gemma4:e4b).</summary>
    LocalGeminiMini,
    /// <summary>Calls Google Gemini Cloud API (generativelanguage.googleapis.com v1beta).</summary>
    CloudGeminiApi
}

public sealed record GeminiInferenceResponse(
    bool Success,
    string OutputText,
    string ProviderUsed,
    string ModelUsed,
    bool IsLocalExecution,
    long ElapsedMs,
    int InputTokens,
    int OutputTokens,
    string StatusNote);

public sealed record LocalGeminiModelStatus(
    bool OllamaReachable,
    bool HasGeminiMini,
    string PreferredLocalModel,
    IReadOnlyList<string> InstalledGeminiFamilyModels,
    bool CloudGeminiKeyConfigured);

/// <summary>
/// FlexKit LLM Second-Stage Semantic Inference Layer combining:
///   1. Google Gemini Cloud API (<see cref="Providers.GeminiProvider"/>, v1beta generateContent)
///   2. Local "Gemini Mini" on-device inference (downloaded <c>gemini-mini:latest</c> / <c>gemma3:1b</c> / <c>gemma4:e4b</c>)
///   3. Runtime API-key override &amp; automatic health discovery so applications like DotNetCCM can run 100% locally or via Gemini API.
/// </summary>
public interface IGeminiInferenceLayer
{
    string? RuntimeGeminiApiKey { get; set; }
    string PreferredLocalModel { get; set; }
    string PreferredCloudModel { get; set; }

    Task<LocalGeminiModelStatus> ProbeStatusAsync(CancellationToken ct = default);

    Task<GeminiInferenceResponse> InferAsync(
        string prompt,
        string? systemInstruction = null,
        GeminiInferenceTier tier = GeminiInferenceTier.AutoHybrid,
        double temperature = 0.3,
        int maxOutputTokens = 1200,
        CancellationToken ct = default);
}

public sealed class GeminiInferenceLayer : IGeminiInferenceLayer
{
    private readonly ILlmClient _llmClient;
    private readonly IHttpClientFactory _httpFactory;
    private readonly LlmOptions _options;
    private readonly ILogger _logger;

    public string? RuntimeGeminiApiKey { get; set; }
    public string PreferredLocalModel { get; set; } = "gemini-mini:latest";
    public string PreferredCloudModel { get; set; } = "gemini-2.5-flash";

    public GeminiInferenceLayer(
        ILlmClient llmClient,
        IHttpClientFactory httpFactory,
        IOptions<LlmOptions>? options = null,
        ILogger<GeminiInferenceLayer>? logger = null)
    {
        _llmClient = llmClient;
        _httpFactory = httpFactory;
        _options = options?.Value ?? new LlmOptions();
        _logger = logger ?? NullLogger<GeminiInferenceLayer>.Instance;
    }

    private string? EffectiveCloudKey =>
        !string.IsNullOrWhiteSpace(RuntimeGeminiApiKey) ? RuntimeGeminiApiKey!.Trim()
        : !string.IsNullOrWhiteSpace(_options.Gemini.ApiKey) ? _options.Gemini.ApiKey
        : Environment.GetEnvironmentVariable("GEMINI_API_KEY")
          ?? Environment.GetEnvironmentVariable("GOOGLE_API_KEY");

    private string OllamaBaseUrl =>
        string.IsNullOrWhiteSpace(_options.Ollama.Endpoint)
            ? "http://localhost:11434"
            : _options.Ollama.Endpoint!.TrimEnd('/');

    public async Task<LocalGeminiModelStatus> ProbeStatusAsync(CancellationToken ct = default)
    {
        var installed = new List<string>();
        bool reachable = false;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            var http = _httpFactory.CreateClient();
            using var resp = await http.GetAsync($"{OllamaBaseUrl}/api/tags", cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                reachable = true;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
                if (doc.RootElement.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in arr.EnumerateArray())
                    {
                        var nm = m.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                        if (nm.Contains("gemini", StringComparison.OrdinalIgnoreCase) ||
                            nm.Contains("gemma", StringComparison.OrdinalIgnoreCase) ||
                            nm.Contains("flexllm", StringComparison.OrdinalIgnoreCase))
                        {
                            installed.Add(nm);
                        }
                    }
                }
            }
        }
        catch
        {
            reachable = false;
        }

        string preferred = installed.FirstOrDefault(m => m.StartsWith("gemini-mini", StringComparison.OrdinalIgnoreCase))
                           ?? installed.FirstOrDefault(m => m.StartsWith("gemma3:1b", StringComparison.OrdinalIgnoreCase))
                           ?? installed.FirstOrDefault(m => m.StartsWith("gemma4:e4b", StringComparison.OrdinalIgnoreCase))
                           ?? installed.FirstOrDefault(m => m.StartsWith("gemma", StringComparison.OrdinalIgnoreCase))
                           ?? PreferredLocalModel;

        bool hasMini = installed.Any(m =>
            m.StartsWith("gemini-mini", StringComparison.OrdinalIgnoreCase) ||
            m.StartsWith("gemma", StringComparison.OrdinalIgnoreCase));

        return new LocalGeminiModelStatus(
            OllamaReachable: reachable,
            HasGeminiMini: hasMini,
            PreferredLocalModel: preferred,
            InstalledGeminiFamilyModels: installed,
            CloudGeminiKeyConfigured: !string.IsNullOrWhiteSpace(EffectiveCloudKey));
    }

    public async Task<GeminiInferenceResponse> InferAsync(
        string prompt,
        string? systemInstruction = null,
        GeminiInferenceTier tier = GeminiInferenceTier.AutoHybrid,
        double temperature = 0.3,
        int maxOutputTokens = 1200,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var cloudKey = EffectiveCloudKey;

        // 1. Cloud Gemini API tier (via FlexKit.Llm GeminiProvider or direct runtime key)
        if (tier == GeminiInferenceTier.CloudGeminiApi ||
            (tier == GeminiInferenceTier.AutoHybrid && !string.IsNullOrWhiteSpace(cloudKey)))
        {
            if (!string.IsNullOrWhiteSpace(cloudKey))
            {
                try
                {
                    var cloudRes = await CallCloudGeminiApiAsync(prompt, systemInstruction, cloudKey!, temperature, maxOutputTokens, ct);
                    sw.Stop();
                    return cloudRes with { ElapsedMs = sw.ElapsedMilliseconds };
                }
                catch (Exception ex) when (tier == GeminiInferenceTier.AutoHybrid)
                {
                    _logger.LogWarning(ex, "Cloud Gemini API failed in AutoHybrid mode; falling back to Local Gemini Mini.");
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    return new GeminiInferenceResponse(
                        false, "", "gemini", PreferredCloudModel, false, sw.ElapsedMilliseconds, 0, 0,
                        $"Gemini Cloud API Error: {ex.Message}");
                }
            }
            else if (tier == GeminiInferenceTier.CloudGeminiApi)
            {
                sw.Stop();
                return new GeminiInferenceResponse(
                    false, "", "gemini", PreferredCloudModel, false, sw.ElapsedMilliseconds, 0, 0,
                    "No GEMINI_API_KEY configured. Enter a Gemini API key or switch tier to Local Gemini Mini.");
            }
        }

        // 2. Local Gemini Mini tier (via FlexKit.Llm ILlmClient -> OllamaProvider -> gemini-mini:latest / gemma3:1b / gemma4:e4b)
        var status = await ProbeStatusAsync(ct);
        var localModel = status.PreferredLocalModel;
        try
        {
            var req = new ChatRequest
            {
                Model = new ModelRef(ProviderKeys.Ollama, localModel),
                Messages = new[] { ChatMessage.User(prompt) },
                System = systemInstruction,
                Temperature = temperature,
                MaxOutputTokens = maxOutputTokens,
                Timeout = TimeSpan.FromSeconds(45)
            };

            var res = await _llmClient.ChatAsync(req, ct);
            sw.Stop();
            return new GeminiInferenceResponse(
                Success: !string.IsNullOrWhiteSpace(res.Text),
                OutputText: res.Text.Trim(),
                ProviderUsed: "flexkit-local-gemini-mini",
                ModelUsed: localModel,
                IsLocalExecution: true,
                ElapsedMs: sw.ElapsedMilliseconds,
                InputTokens: res.Usage?.Input ?? 0,
                OutputTokens: res.Usage?.Output ?? 0,
                StatusNote: $"Executed locally on Mac via FlexKit.Llm ({localModel}) in {sw.ElapsedMilliseconds} ms.");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new GeminiInferenceResponse(
                false, "", "flexkit-local-gemini-mini", localModel, true, sw.ElapsedMilliseconds, 0, 0,
                $"Local Gemini Mini inference unavailable ({ex.Message}).");
        }
    }

    private async Task<GeminiInferenceResponse> CallCloudGeminiApiAsync(
        string prompt,
        string? systemInstruction,
        string apiKey,
        double temperature,
        int maxOutputTokens,
        CancellationToken ct)
    {
        // If API key is already in environment/options, route straight through FlexKit.Llm's GeminiProvider;
        // if supplied dynamically at runtime via UI, send v1beta generateContent with x-goog-api-key header.
        if (string.IsNullOrWhiteSpace(RuntimeGeminiApiKey) &&
            _llmClient.TryResolve(ProviderKeys.Gemini, out var gemProv) &&
            gemProv is { IsConfigured: true })
        {
            var req = new ChatRequest
            {
                Model = new ModelRef(ProviderKeys.Gemini, PreferredCloudModel),
                Messages = new[] { ChatMessage.User(prompt) },
                System = systemInstruction,
                Temperature = temperature,
                MaxOutputTokens = maxOutputTokens,
                Timeout = TimeSpan.FromSeconds(45)
            };
            var res = await _llmClient.ChatAsync(req, ct);
            return new GeminiInferenceResponse(
                Success: !string.IsNullOrWhiteSpace(res.Text),
                OutputText: res.Text.Trim(),
                ProviderUsed: "flexkit-gemini-api",
                ModelUsed: PreferredCloudModel,
                IsLocalExecution: false,
                ElapsedMs: (long)res.Elapsed.TotalMilliseconds,
                InputTokens: res.Usage?.Input ?? 0,
                OutputTokens: res.Usage?.Output ?? 0,
                StatusNote: $"Executed via Google Gemini API ({PreferredCloudModel}) through FlexKit.Llm GeminiProvider.");
        }

        var http = _httpFactory.CreateClient();
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(PreferredCloudModel)}:generateContent";
        using var msg = new HttpRequestMessage(HttpMethod.Post, url);
        msg.Headers.Add("x-goog-api-key", apiKey);

        var payload = new Dictionary<string, object?>
        {
            ["contents"] = new[]
            {
                new { role = "user", parts = new[] { new { text = prompt } } }
            },
            ["generationConfig"] = new
            {
                temperature,
                maxOutputTokens
            }
        };
        if (!string.IsNullOrWhiteSpace(systemInstruction))
        {
            payload["systemInstruction"] = new
            {
                parts = new[] { new { text = systemInstruction } }
            };
        }

        msg.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await http.SendAsync(msg, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}: {body}");

        using var doc = JsonDocument.Parse(body);
        var textSb = new StringBuilder();
        if (doc.RootElement.TryGetProperty("candidates", out var cands) && cands.GetArrayLength() > 0)
        {
            var first = cands[0];
            if (first.TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts))
            {
                foreach (var p in parts.EnumerateArray())
                {
                    if (p.TryGetProperty("text", out var t))
                        textSb.Append(t.GetString());
                }
            }
        }

        return new GeminiInferenceResponse(
            Success: textSb.Length > 0,
            OutputText: textSb.ToString().Trim(),
            ProviderUsed: "flexkit-gemini-api",
            ModelUsed: PreferredCloudModel,
            IsLocalExecution: false,
            ElapsedMs: 0,
            InputTokens: 0,
            OutputTokens: 0,
            StatusNote: $"Executed via Google Gemini Cloud API ({PreferredCloudModel}).");
    }
}
