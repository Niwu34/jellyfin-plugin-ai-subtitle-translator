using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.SubtitleTranslator.Engine;

/// <summary>Which kind of API the model is reached through.</summary>
public enum LlmProvider
{
    /// <summary>Google Gemini API (has a free tier: an API key from aistudio.google.com, no subscription).</summary>
    Gemini = 0,

    /// <summary>Anything that speaks the OpenAI chat API: OpenAI, OpenRouter, Groq, Ollama, LM Studio, ...</summary>
    OpenAiCompatible = 1,

    /// <summary>Anthropic's Claude API (Messages API).</summary>
    Anthropic = 2,
}

public sealed class LlmSettings
{
    public LlmProvider Provider { get; set; } = LlmProvider.Gemini;

    public string ApiKey { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    /// <summary>Gets or sets a second model to switch to when the first is overloaded (HTTP 503) again and again.</summary>
    public string FallbackModel { get; set; } = string.Empty;

    /// <summary>Gets or sets the base URL for OpenAI-compatible APIs, e.g. http://localhost:11434/v1 .</summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets how many requests a minute at most (free tiers are tight).</summary>
    public int RequestsPerMinute { get; set; } = 8;

    /// <summary>Gets or sets how often a busy or failing API is asked again before giving up (0 for a quick check).</summary>
    public int MaxRetries { get; set; } = 8;
}

/// <summary>The model answered, but not usably (e.g. cut off, blocked): worth one more try.</summary>
public sealed class LlmAnswerException(string message) : Exception(message);

/// <summary>Sends one prompt, gets one JSON answer. Waits and retries when the API says "too many requests".</summary>
public sealed partial class LlmClient(HttpClient http, LlmSettings settings, Action<string>? log = null)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime _nextSlot = DateTime.MinValue;
    private int _overloaded;

    /// <summary>Gets the model in use: the fallback once the main one was overloaded three times in a row.</summary>
    public string ActiveModel { get; private set; } = settings.Model;

    public int Requests { get; private set; }

    public async Task<JsonNode> JsonAsync(string system, string user, CancellationToken ct)
    {
        Exception? last = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var text = await CompleteAsync(system, user, ct).ConfigureAwait(false);
            try
            {
                return ParseJson(text);
            }
            catch (Exception e) when (e is JsonException or LlmAnswerException)
            {
                last = e;
                log?.Invoke($"answer was not valid JSON (try {attempt + 1}): {e.Message}");
            }
        }

        throw new LlmAnswerException("the model did not return valid JSON: " + last?.Message);
    }

    /// <summary>Models sometimes wrap JSON in ```json fences or add a sentence around it.</summary>
    public static JsonNode ParseJson(string text)
    {
        text = text.Trim();
        var fence = Fence().Match(text);
        if (fence.Success)
        {
            text = fence.Groups[1].Value.Trim();
        }

        int a = text.IndexOfAny(['{', '[']);
        int b = text.LastIndexOfAny(['}', ']']);
        if (a < 0 || b <= a)
        {
            throw new LlmAnswerException("no JSON in the answer");
        }

        // (models like to leave a comma after the last element: no reason to ask again for that)
        return JsonNode.Parse(text[a..(b + 1)], null, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip })
            ?? throw new LlmAnswerException("empty JSON");
    }

    [GeneratedRegex(@"```(?:json)?\s*(.*?)```", RegexOptions.Singleline)]
    private static partial Regex Fence();

    public async Task<string> CompleteAsync(string system, string user, CancellationToken ct)
    {
        int waits = 0;
        bool jsonMode = true;
        bool temperature = true;
        while (true)
        {
            await SlotAsync(ct).ConfigureAwait(false);
            using var req = settings.Provider switch
            {
                LlmProvider.Gemini => GeminiRequest(system, user),
                LlmProvider.Anthropic => AnthropicRequest(system, user),
                _ => OpenAiRequest(system, user, jsonMode, temperature),
            };
            Requests++;
            HttpResponseMessage res;
            try
            {
                res = await http.SendAsync(req, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                if (++waits > Math.Min(6, settings.MaxRetries))
                {
                    throw;
                }

                log?.Invoke($"network problem ({e.Message}); trying again in 20 s");
                await Task.Delay(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                continue;
            }

            using (res)
            {
                var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (res.IsSuccessStatusCode)
                {
                    _overloaded = 0;
                    return settings.Provider switch
                    {
                        LlmProvider.Gemini => GeminiText(body),
                        LlmProvider.Anthropic => AnthropicText(body),
                        _ => OpenAiText(body),
                    };
                }

                int code = (int)res.StatusCode;
                if (code == 400 && settings.Provider == LlmProvider.OpenAiCompatible && jsonMode && body.Contains("response_format", StringComparison.OrdinalIgnoreCase))
                {
                    jsonMode = false;   // (this server does not know JSON mode: ask without it)
                    continue;
                }

                if (code == 503 && ++_overloaded >= 3 && settings.FallbackModel.Length > 0 && ActiveModel != settings.FallbackModel)
                {
                    log?.Invoke($"{ActiveModel} is overloaded; using {settings.FallbackModel} instead");
                    ActiveModel = settings.FallbackModel;
                    _overloaded = 0;
                    continue;
                }

                if (code == 400 && settings.Provider == LlmProvider.OpenAiCompatible && temperature && body.Contains("temperature", StringComparison.OrdinalIgnoreCase))
                {
                    temperature = false;   // (newer OpenAI models accept only their default temperature)
                    continue;
                }

                if ((code == 429 || code >= 500) && waits < settings.MaxRetries)
                {
                    var delay = RetryDelay(res, body, waits);
                    if (code == 429 && body.Contains("PerDay", StringComparison.OrdinalIgnoreCase))
                    {
                        // the backup model has an allowance of its own: carry on with it instead of stopping for the day
                        if (settings.FallbackModel.Length > 0 && ActiveModel != settings.FallbackModel)
                        {
                            log?.Invoke($"the daily allowance of {ActiveModel} is used up; using {settings.FallbackModel} instead");
                            ActiveModel = settings.FallbackModel;
                            _overloaded = 0;
                            continue;
                        }

                        throw new HttpRequestException($"The daily free quota of {ActiveModel} is used up (HTTP 429). It continues at the next run. {Short(body)}");
                    }

                    log?.Invoke($"HTTP {code} from the API; waiting {delay.TotalSeconds:0} s");
                    waits++;
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                    continue;
                }

                throw new HttpRequestException($"The API answered HTTP {code}: {Short(body)}");
            }
        }
    }

    private static string Short(string s)
    {
        try
        {
            var e = JsonNode.Parse(s)?["error"];
            var msg = e is JsonObject ? e["message"]?.GetValue<string>() : e?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(msg))
            {
                s = msg;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
        }

        return s.Length > 300 ? s[..300] + "…" : s;
    }

    private static TimeSpan RetryDelay(HttpResponseMessage res, string body, int n)
    {
        if (res.Headers.RetryAfter?.Delta is { } d)
        {
            return d + TimeSpan.FromSeconds(1);
        }

        var m = RetryIn().Match(body);   // Gemini: "retryDelay": "37s" / "Please retry in 37.2s"
        if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var s))
        {
            return TimeSpan.FromSeconds(Math.Min(s + 2, 120));
        }

        return TimeSpan.FromSeconds(Math.Min(15 * Math.Pow(2, n), 120));
    }

    [GeneratedRegex(@"tts|image|banana|robotics|computer-use|transcribe|omni|embed|audio|live|customtools|whisper|dall-e|moderation|realtime|sora|rerank|guard", RegexOptions.IgnoreCase)]
    private static partial Regex NotForText();

    [GeneratedRegex(@"retry(?:Delay""\s*:\s*""| in )([\d.]+)s", RegexOptions.IgnoreCase)]
    private static partial Regex RetryIn();

    private async Task SlotAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = DateTime.UtcNow;
            if (_nextSlot > now)
            {
                await Task.Delay(_nextSlot - now, ct).ConfigureAwait(false);
            }

            _nextSlot = DateTime.UtcNow + TimeSpan.FromSeconds(60.0 / Math.Clamp(settings.RequestsPerMinute, 1, 600));
        }
        finally
        {
            _gate.Release();
        }
    }

    private HttpRequestMessage GeminiRequest(string system, string user)
    {
        var body = new JsonObject
        {
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = system }) },
            ["contents"] = new JsonArray(new JsonObject { ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["text"] = user }) }),
            ["generationConfig"] = new JsonObject { ["temperature"] = 0.3, ["responseMimeType"] = "application/json" },
            // subtitles of a thriller are not a safety problem: without this, harmless episodes get refused
            ["safetySettings"] = new JsonArray(new[] { "HARM_CATEGORY_HARASSMENT", "HARM_CATEGORY_HATE_SPEECH", "HARM_CATEGORY_SEXUALLY_EXPLICIT", "HARM_CATEGORY_DANGEROUS_CONTENT" }
                .Select(c => (JsonNode)new JsonObject { ["category"] = c, ["threshold"] = "BLOCK_NONE" }).ToArray()),
        };
        var model = ActiveModel.StartsWith("models/", StringComparison.Ordinal) ? ActiveModel[7..] : ActiveModel;
        var req = new HttpRequestMessage(HttpMethod.Post, $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent");
        req.Headers.Add("x-goog-api-key", settings.ApiKey);
        req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return req;
    }

    private static string GeminiText(string body)
    {
        var j = JsonNode.Parse(body);
        var cand = j?["candidates"]?[0];
        var parts = cand?["content"]?["parts"]?.AsArray();
        var text = parts is null ? string.Empty : string.Concat(parts.Where(p => p?["thought"]?.GetValue<bool>() != true).Select(p => p?["text"]?.GetValue<string>()));
        var finish = cand?["finishReason"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new LlmAnswerException($"empty answer (finishReason {finish ?? j?["promptFeedback"]?["blockReason"]?.GetValue<string>() ?? "unknown"})");
        }

        if (finish == "MAX_TOKENS")
        {
            throw new LlmAnswerException("the answer was cut off (too long)");
        }

        return text;
    }

    // Claude: plain HTTP on purpose (not the Anthropic NuGet SDK). A Jellyfin plugin is one DLL loaded into the
    // server; extra assemblies would have to ship with it and can clash with the server's own. The other two
    // services are spoken to the same way.
    private const string AnthropicVersion = "2026-10-21";

    private HttpRequestMessage AnthropicRequest(string system, string user)
    {
        var body = new JsonObject
        {
            ["model"] = ActiveModel,
            ["max_tokens"] = 16000,
            ["system"] = system,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = user }),
        };
        var req = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages");
        req.Headers.Add("x-api-key", settings.ApiKey);
        req.Headers.Add("anthropic-version", AnthropicVersion);
        req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return req;
    }

    private static string AnthropicText(string body)
    {
        var j = JsonNode.Parse(body);
        var stop = j?["stop_reason"]?.GetValue<string>();
        if (stop == "refusal")
        {
            throw new LlmAnswerException("the model declined this request (" + (j?["stop_details"]?["category"]?.GetValue<string>() ?? "no category") + ")");
        }

        if (stop == "max_tokens")
        {
            throw new LlmAnswerException("the answer was cut off (too long)");
        }

        var text = string.Concat((j?["content"]?.AsArray() ?? []).Where(b => b?["type"]?.GetValue<string>() == "text").Select(b => b?["text"]?.GetValue<string>()));
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new LlmAnswerException("empty answer");
        }

        return text;
    }

    private HttpRequestMessage OpenAiRequest(string system, string user, bool json, bool temperature)
    {
        var body = new JsonObject
        {
            ["model"] = ActiveModel,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = system },
                new JsonObject { ["role"] = "user", ["content"] = user }),
        };
        if (temperature)
        {
            body["temperature"] = 0.3;
        }

        if (json)
        {
            body["response_format"] = new JsonObject { ["type"] = "json_object" };
        }

        var baseUrl = (string.IsNullOrWhiteSpace(settings.BaseUrl) ? "https://api.openai.com/v1" : settings.BaseUrl).TrimEnd('/');
        var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/chat/completions");
        if (!string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        }

        req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return req;
    }

    private static string OpenAiText(string body)
    {
        var choice = JsonNode.Parse(body)?["choices"]?[0];
        var text = choice?["message"]?["content"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new LlmAnswerException("empty answer");
        }

        if (choice?["finish_reason"]?.GetValue<string>() == "length")
        {
            throw new LlmAnswerException("the answer was cut off (too long)");
        }

        return text;
    }

    /// <summary>The models this key can use (for the settings page's list).</summary>
    public async Task<List<string>> ListModelsAsync(CancellationToken ct)
    {
        var names = new List<string>();
        if (settings.Provider == LlmProvider.Gemini)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://generativelanguage.googleapis.com/v1beta/models?pageSize=200");
            req.Headers.Add("x-goog-api-key", settings.ApiKey);
            using var res = await http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"HTTP {(int)res.StatusCode}: {Short(body)}");
            }

            foreach (var m in JsonNode.Parse(body)?["models"]?.AsArray() ?? [])
            {
                var methods = m?["supportedGenerationMethods"]?.AsArray().Select(x => x?.GetValue<string>());
                var name = m?["name"]?.GetValue<string>() ?? string.Empty;
                if (methods?.Contains("generateContent") == true && name.Contains("gemini", StringComparison.OrdinalIgnoreCase) && !NotForText().IsMatch(name))
                {
                    names.Add(name.Replace("models/", string.Empty, StringComparison.Ordinal));
                }
            }
        }
        else if (settings.Provider == LlmProvider.Anthropic)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/v1/models?limit=100");
            req.Headers.Add("x-api-key", settings.ApiKey);
            req.Headers.Add("anthropic-version", AnthropicVersion);
            using var res = await http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"HTTP {(int)res.StatusCode}: {Short(body)}");
            }

            foreach (var m in JsonNode.Parse(body)?["data"]?.AsArray() ?? [])
            {
                if (m?["id"]?.GetValue<string>() is { } id)
                {
                    names.Add(id);
                }
            }
        }
        else
        {
            var baseUrl = (string.IsNullOrWhiteSpace(settings.BaseUrl) ? "https://api.openai.com/v1" : settings.BaseUrl).TrimEnd('/');
            using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/models");
            if (!string.IsNullOrWhiteSpace(settings.ApiKey))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
            }

            using var res = await http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"HTTP {(int)res.StatusCode}: {Short(body)}");
            }

            foreach (var m in JsonNode.Parse(body)?["data"]?.AsArray() ?? [])
            {
                if (m?["id"]?.GetValue<string>() is { } id && !NotForText().IsMatch(id))
                {
                    names.Add(id);
                }
            }
        }

        names.Sort(StringComparer.OrdinalIgnoreCase);
        return names;
    }
}
