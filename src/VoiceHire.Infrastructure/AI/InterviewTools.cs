namespace VoiceHire.Infrastructure.AI;

/// <summary>
/// Function tools the interviewer model can call. They are always answered server-side (by the call
/// monitor for voice, by TextInterviewService for chat). Defined once, shaped per provider.
/// </summary>
internal static class InterviewTools
{
    public const string GetNextQuestion = "get_next_question";
    public const string EndInterview = "end_interview";

    private sealed record Tool(string Name, string Description, object Parameters);

    private static readonly Tool[] Tools =
    [
        new(GetNextQuestion,
            "Get the next main interview question. Call this to start the interview and whenever the current topic is finished.",
            new
            {
                type = "object",
                properties = new
                {
                    previous_answer = new
                    {
                        type = "string",
                        @enum = new[] { "none", "strong", "partial", "weak", "no_answer" },
                        description = "Your honest read of the candidate's answer to the previous main question, or 'none' for the first question."
                    }
                },
                required = new[] { "previous_answer" },
                additionalProperties = false
            }),
        new(EndInterview,
            "End the interview. Call when get_next_question reports the interview is over, or when the candidate asks to stop.",
            new
            {
                type = "object",
                properties = new
                {
                    reason = new { type = "string", description = "Short reason the interview is ending." }
                },
                required = new[] { "reason" },
                additionalProperties = false
            })
    ];

    /// <summary>OpenAI Realtime and Responses API shape.</summary>
    public static object[] Definitions =>
        Tools.Select(t => (object)new { type = "function", name = t.Name, description = t.Description, parameters = t.Parameters }).ToArray();

    /// <summary>Gemini generateContent shape: one tool holding all function declarations, parameters as JSON Schema.</summary>
    public static object[] GeminiDefinitions =>
    [
        new
        {
            functionDeclarations = Tools.Select(t => new { name = t.Name, description = t.Description, parametersJsonSchema = t.Parameters }).ToArray()
        }
    ];
}
