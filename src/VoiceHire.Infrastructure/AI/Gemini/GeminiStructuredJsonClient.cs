using System.Text.Json;
using Microsoft.Extensions.Options;
using VoiceHire.Application.Abstractions;

namespace VoiceHire.Infrastructure.AI.Gemini;

/// <summary>Structured JSON output on Gemini via generationConfig.responseJsonSchema.</summary>
public class GeminiStructuredJsonClient(HttpClient http, IOptions<GeminiOptions> options) : IStructuredJsonClient
{
    public string ModelFor(AiTask task) => task switch
    {
        AiTask.Assessment => options.Value.AssessmentModel,
        AiTask.QuestionExtraction => options.Value.QuestionExtractionModel,
        _ => options.Value.TextInterviewModel
    };

    public async Task<JsonDocument> GetJsonAsync(AiTask task, string instructions, string input, string schemaName, object schema, CancellationToken cancellationToken)
    {
        var model = ModelFor(task);
        var body = new
        {
            systemInstruction = new { parts = new[] { new { text = instructions } } },
            contents = new[] { new { role = "user", parts = new[] { new { text = input } } } },
            generationConfig = new { responseMimeType = "application/json", responseJsonSchema = schema }
        };

        using var response = await GeminiApi.GenerateContentAsync(http, model, body, cancellationToken,
            options.Value.FallbackModels, TimeSpan.FromSeconds(options.Value.DocumentTimeoutSeconds));
        var text = GeminiApi.Text(GeminiApi.FirstCandidateContent(response.RootElement));
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new AiServiceException(AiFailure.Unavailable, $"Gemini returned malformed JSON for {schemaName}. Try again.", ex);
        }
    }
}
