namespace VoiceHire.Infrastructure.AI.Gemini;

public class GeminiOptions
{
    public const string Section = "Gemini";

    /// <summary>Google AI Studio key. Server-side only: set with user-secrets, never in appsettings.json.</summary>
    public string ApiKey { get; set; } = "";
    public string BaseUrl { get; set; } = "https://generativelanguage.googleapis.com/v1beta/";

    public string TextInterviewModel { get; set; } = "gemini-3.8-flash";
    public string AssessmentModel { get; set; } = "gemini-3.8-flash";
    public string QuestionExtractionModel { get; set; } = "gemini-3.8-flash";

    /// <summary>Per-attempt time limit for chat replies; a slower answer is treated as "model busy".</summary>
    public int ChatTimeoutSeconds { get; set; } = 20;

    /// <summary>Per-attempt time limit for scoring and reading documents, which produce longer answers.</summary>
    public int DocumentTimeoutSeconds { get; set; } = 120;

    /// <summary>Tried in order when the chosen model is overloaded (503) even after retries.</summary>
    public List<string> FallbackModels { get; set; } = ["gemini-3.6-flash", "gemini-3.5-flash-lite"];
}
