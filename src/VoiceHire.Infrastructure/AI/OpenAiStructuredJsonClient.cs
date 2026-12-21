using System.Text.Json;
using Microsoft.Extensions.Options;

namespace VoiceHire.Infrastructure.AI;

public class OpenAiStructuredJsonClient(HttpClient http, IOptions<OpenAiOptions> options) : IStructuredJsonClient
{
    public string ModelFor(AiTask task) => task switch
    {
        AiTask.Assessment => options.Value.AssessmentModel,
        AiTask.QuestionExtraction => options.Value.QuestionExtractionModel,
        _ => options.Value.TextInterviewModel
    };

    public Task<JsonDocument> GetJsonAsync(AiTask task, string instructions, string input, string schemaName, object schema, CancellationToken cancellationToken) =>
        OpenAiResponses.GetStructuredAsync(http, ModelFor(task), instructions, input, schemaName, schema, cancellationToken);
}
