using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using VoiceHire.Application.Abstractions;

namespace VoiceHire.Infrastructure.AI.Gemini;

/// <summary>Calls Gemini's generateContent and turns failures into an <see cref="AiServiceException"/> that says what to fix.</summary>
internal static class GeminiApi
{
    public const string ApiKeyHeader = "x-goog-api-key";

    public static void Configure(HttpClient client, GeminiOptions o)
    {
        client.BaseAddress = new Uri(o.BaseUrl);
        client.DefaultRequestHeaders.Remove(ApiKeyHeader);
        if (!string.IsNullOrWhiteSpace(o.ApiKey)) client.DefaultRequestHeaders.Add(ApiKeyHeader, o.ApiKey.Trim());
    }

    /// <summary>
    /// Calls <paramref name="model"/>; if it stays overloaded after retries, tries each fallback model in turn.
    /// Permanent errors (bad key, unknown model, quota) are reported immediately.
    /// </summary>
    public static async Task<JsonDocument> GenerateContentAsync(
        HttpClient http, string model, object body, CancellationToken ct,
        IReadOnlyList<string>? fallbackModels = null, TimeSpan? attemptTimeout = null)
    {
        if (!http.DefaultRequestHeaders.Contains(ApiKeyHeader))
            throw new AiServiceException(AiFailure.NotConfigured, "No Gemini API key is set. Add Gemini:ApiKey with dotnet user-secrets, then restart the app.");

        var timeout = attemptTimeout ?? TimeSpan.FromSeconds(30);
        var now = DateTimeOffset.UtcNow;
        // Models that were recently busy go to the back of the queue, so one overloaded model
        // doesn't add a timeout to every message for the next few minutes.
        var models = new[] { model }.Concat(fallbackModels ?? [])
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Distinct()
            .OrderBy(m => BusyUntil.TryGetValue(m, out var until) && until > now)
            .ToList();
        for (var i = 0; ; i++)
        {
            try
            {
                // Only the last model is retried: while a backup exists, switching is faster than waiting on a busy model.
                var result = await CallModelAsync(http, models[i], body, timeout, retryWhenBusy: i == models.Count - 1, ct);
                BusyUntil.TryRemove(models[i], out _);
                return result;
            }
            catch (AiServiceException ex) when (ex.Data.Contains(TransientKey) && i < models.Count - 1)
            {
                BusyUntil[models[i]] = DateTimeOffset.UtcNow + BusyCooldown;
            }
            catch (AiServiceException ex) when (ex.Data.Contains(TransientKey) && models.Count > 1)
            {
                throw new AiServiceException(AiFailure.Unavailable,
                    $"Gemini is busy right now (tried {string.Join(", ", models)}). Wait a minute and try again.", ex);
            }
        }
    }

    private const string TransientKey = "transient";

    private static readonly TimeSpan BusyCooldown = TimeSpan.FromMinutes(3);
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> BusyUntil = new();

    /// <summary>
    /// One model, with retries. "Model overloaded" (503), transient server errors and slow answers are
    /// common on the free tier: an overloaded model sometimes holds the connection open instead of
    /// replying, so each attempt has its own time limit and a timeout counts as "busy".
    /// </summary>
    private static async Task<JsonDocument> CallModelAsync(HttpClient http, string model, object body, TimeSpan attemptTimeout, bool retryWhenBusy, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var canRetry = retryWhenBusy && attempt <= RetryDelays.Length;
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attemptCts.CancelAfter(attemptTimeout);

            HttpStatusCode status;
            string json;
            try
            {
                using var response = await http.PostAsJsonAsync($"models/{Uri.EscapeDataString(model)}:generateContent", body, attemptCts.Token);
                status = response.StatusCode;
                json = await response.Content.ReadAsStringAsync(attemptCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // A model that hangs once usually hangs again: move to the next model instead of retrying.
                var timeout = new AiServiceException(AiFailure.Unavailable,
                    $"Gemini didn't answer within {attemptTimeout.TotalSeconds:0} seconds (\"{model}\" is probably overloaded). Wait a minute and try again.");
                timeout.Data[TransientKey] = true;
                throw timeout;
            }
            catch (HttpRequestException ex)
            {
                throw new AiServiceException(AiFailure.Unavailable, "Gemini couldn't be reached. Check the internet connection or proxy, then try again.", ex);
            }

            if ((int)status is >= 200 and < 300) return JsonDocument.Parse(json);

            if (IsTransient(status) && canRetry)
            {
                await Task.Delay(RetryDelays[attempt - 1], ct);
                continue;
            }
            var error = ToException(status, json, model);
            if (IsTransient(status)) error.Data[TransientKey] = true;
            throw error;
        }
    }

    /// <summary>Delay before each retry of the same model; its length is the number of retries.</summary>
    internal static TimeSpan[] RetryDelays { get; set; } = [TimeSpan.FromSeconds(2)];

    private static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.ServiceUnavailable or HttpStatusCode.InternalServerError or HttpStatusCode.GatewayTimeout;

    /// <summary>The first candidate's content, or an exception explaining why there is none (e.g. blocked by safety filters).</summary>
    public static JsonElement FirstCandidateContent(JsonElement response)
    {
        if (response.TryGetProperty("promptFeedback", out var feedback) && feedback.TryGetProperty("blockReason", out var block))
            throw new AiServiceException(AiFailure.Unavailable, $"Gemini blocked the request ({block.GetString()}).");

        if (!response.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
            throw new AiServiceException(AiFailure.Unavailable, "Gemini returned no answer. Try again.");

        var candidate = candidates[0];
        if (!candidate.TryGetProperty("content", out var content))
        {
            var reason = candidate.TryGetProperty("finishReason", out var r) ? r.GetString() : "unknown";
            throw new AiServiceException(AiFailure.Unavailable, $"Gemini returned no content (finish reason: {reason}). Try again.");
        }
        return content;
    }

    /// <summary>Joins the visible text parts; thought summaries are skipped.</summary>
    public static string Text(JsonElement content)
    {
        if (!content.TryGetProperty("parts", out var parts)) return "";
        var sb = new StringBuilder();
        foreach (var part in parts.EnumerateArray())
        {
            if (part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True) continue;
            if (part.TryGetProperty("text", out var text)) sb.Append(text.GetString());
        }
        return sb.ToString();
    }

    internal static AiServiceException ToException(HttpStatusCode status, string json, string model)
    {
        string? message = null, statusText = null, reason = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                message = error.TryGetProperty("message", out var m) ? m.GetString() : null;
                statusText = error.TryGetProperty("status", out var s) ? s.GetString() : null;
                if (error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
                    reason = details.EnumerateArray()
                        .Select(d => d.TryGetProperty("reason", out var r) ? r.GetString() : null)
                        .FirstOrDefault(r => r is not null);
            }
        }
        catch (JsonException) { }

        // Google reports a bad key as 400 API_KEY_INVALID, not 401.
        var badKey = reason is "API_KEY_INVALID" or "API_KEY_EXPIRED" || (message?.Contains("API key not valid", StringComparison.OrdinalIgnoreCase) ?? false);
        if (badKey || status == HttpStatusCode.Unauthorized)
            return new(AiFailure.InvalidKey, "Google rejected the Gemini API key. Copy the whole key again from Google AI Studio (it usually starts with \"AIza\"), then restart the app.");

        return status switch
        {
            HttpStatusCode.Forbidden => new(AiFailure.InvalidKey,
                "Google refused the Gemini key. It may be restricted to other APIs or websites, or the Generative Language API isn't enabled for its project."),
            HttpStatusCode.TooManyRequests => new(AiFailure.RateLimited,
                $"Gemini quota or rate limit reached for \"{model}\". Free-tier limits reset each minute and day: wait and try again, or enable billing in Google AI Studio."),
            HttpStatusCode.ServiceUnavailable or HttpStatusCode.InternalServerError or HttpStatusCode.GatewayTimeout => new(AiFailure.Unavailable,
                $"Gemini is busy right now (high demand for \"{model}\"). Wait a minute and try again, or set a different model in the Gemini section of appsettings."),
            HttpStatusCode.NotFound => new(AiFailure.ModelNotFound,
                $"The Gemini model \"{model}\" isn't available. Change the model name in the Gemini section of appsettings, then restart."),
            _ => new(AiFailure.Unavailable, $"Gemini returned an error ({(int)status} {statusText}): {message ?? "no details"}")
        };
    }
}
