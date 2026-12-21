using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VoiceHire.Application.Abstractions;

namespace VoiceHire.Infrastructure.AI;

/// <summary>Responses API helpers shared by the evaluator, question extractor and text interviewer.</summary>
internal static class OpenAiResponses
{
    /// <summary>Calls the Responses API with a strict JSON schema and returns the parsed output.</summary>
    public static async Task<JsonDocument> GetStructuredAsync(
        HttpClient http, string model, string instructions, string input, string schemaName, object schema, CancellationToken ct)
    {
        var body = new
        {
            model,
            instructions,
            input,
            text = new { format = new { type = "json_schema", name = schemaName, strict = true, schema } }
        };

        using var response = await PostAsync(http, body, model, ct);
        return JsonDocument.Parse(ExtractOutputText(response.RootElement));
    }

    /// <summary>POSTs to /responses and turns failures into an <see cref="AiServiceException"/> that says what to fix.</summary>
    public static async Task<JsonDocument> PostAsync(HttpClient http, object body, string model, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(http.DefaultRequestHeaders.Authorization?.Parameter))
            throw new AiServiceException(AiFailure.NotConfigured, "No OpenAI API key is set. Add OpenAI:ApiKey with dotnet user-secrets, then restart the app.");

        HttpResponseMessage response;
        try
        {
            response = await http.PostAsJsonAsync("responses", body, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new AiServiceException(AiFailure.Unavailable, "OpenAI couldn't be reached. Check the internet connection or proxy, then try again.", ex);
        }

        using (response)
        {
            var json = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode) throw ToException(response.StatusCode, json, model);
            return JsonDocument.Parse(json);
        }
    }

    internal static AiServiceException ToException(HttpStatusCode status, string json, string model)
    {
        string? code = null, type = null, message = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                code = error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                type = error.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            }
        }
        catch (JsonException) { }

        // Provider messages are only shown for the generic case; 401 messages can include a masked key.
        return (status, code ?? type) switch
        {
            (HttpStatusCode.Unauthorized, _) => new(AiFailure.InvalidKey,
                "OpenAI rejected the API key. Check you pasted the whole key (it starts with \"sk-\"), that it hasn't been revoked, then restart the app."),
            (HttpStatusCode.TooManyRequests, "insufficient_quota") => new(AiFailure.QuotaExceeded,
                "Your OpenAI account has no credit. Add a payment method or credit at platform.openai.com › Settings › Billing."),
            (HttpStatusCode.TooManyRequests, _) => new(AiFailure.RateLimited,
                "OpenAI is rate-limiting requests. Wait a minute and try again."),
            (_, "model_not_found") or (HttpStatusCode.NotFound, _) => new(AiFailure.ModelNotFound,
                $"The model \"{model}\" isn't available to your OpenAI account. Change the model name in appsettings.json (OpenAI section), then restart."),
            (HttpStatusCode.Forbidden, _) => new(AiFailure.ModelNotFound,
                $"Your OpenAI account isn't allowed to use \"{model}\" (it may need organisation verification). Try another model in appsettings.json."),
            _ => new(AiFailure.Unavailable, $"OpenAI returned an error ({(int)status}): {message ?? "no details"}")
        };
    }

    private static string ExtractOutputText(JsonElement response)
    {
        foreach (var item in response.GetProperty("output").EnumerateArray())
        {
            if (item.GetProperty("type").GetString() != "message") continue;
            foreach (var content in item.GetProperty("content").EnumerateArray())
            {
                switch (content.GetProperty("type").GetString())
                {
                    case "output_text": return content.GetProperty("text").GetString()!;
                    case "refusal": throw new InvalidOperationException($"Model refused: {content.GetProperty("refusal").GetString()}");
                }
            }
        }
        throw new InvalidOperationException("Response contained no output text.");
    }
}
