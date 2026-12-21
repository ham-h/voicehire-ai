using System.Text.Json;

namespace VoiceHire.Infrastructure.AI;

/// <summary>Which job a model call is for; each provider maps it to its own configured model.</summary>
public enum AiTask
{
    TextInterview,
    Assessment,
    QuestionExtraction
}

/// <summary>
/// "Give me JSON matching this schema": the one capability the evaluator and the question extractor need.
/// Implemented per provider, so prompts and schemas are written once.
/// </summary>
public interface IStructuredJsonClient
{
    string ModelFor(AiTask task);

    Task<JsonDocument> GetJsonAsync(AiTask task, string instructions, string input, string schemaName, object schema, CancellationToken cancellationToken);
}

/// <summary>Selects the provider for text-based AI work. Voice interviews always use the OpenAI Realtime API.</summary>
public class AiOptions
{
    public const string Section = "AI";

    public AiProvider Provider { get; set; } = AiProvider.OpenAI;
}

public enum AiProvider
{
    OpenAI,
    Gemini
}
