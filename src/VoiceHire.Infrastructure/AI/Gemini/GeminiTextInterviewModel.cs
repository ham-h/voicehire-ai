using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using VoiceHire.Application.Abstractions;
using VoiceHire.Domain.Enums;

namespace VoiceHire.Infrastructure.AI.Gemini;

/// <summary>
/// Text-chat interviewer on Gemini generateContent with function calling. Stateless: the conversation
/// is rebuilt from the database each turn, and within a turn the model's content (including any
/// thought signatures) is echoed back unchanged alongside the function results, as Gemini requires.
/// </summary>
public class GeminiTextInterviewModel(HttpClient http, IOptions<GeminiOptions> options) : ITextInterviewModel
{
    private const int MaxToolRounds = 4;
    private const string JoinedMarker = "(The candidate has joined the chat.)";

    public async Task<string> RespondAsync(
        string instructions,
        IReadOnlyList<ChatMessage> conversation,
        Func<string, string, Task<string>> handleToolCall,
        CancellationToken cancellationToken)
    {
        var model = options.Value.TextInterviewModel;
        var contents = BuildContents(conversation);

        for (var round = 0; ; round++)
        {
            var body = new JsonObject
            {
                ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = instructions }) },
                ["contents"] = contents.DeepClone(),
                ["tools"] = JsonSerializer.SerializeToNode(InterviewTools.GeminiDefinitions),
                ["toolConfig"] = new JsonObject { ["functionCallingConfig"] = new JsonObject { ["mode"] = "AUTO" } }
            };

            using var response = await GeminiApi.GenerateContentAsync(http, model, body, cancellationToken,
                options.Value.FallbackModels, TimeSpan.FromSeconds(options.Value.ChatTimeoutSeconds));
            var content = GeminiApi.FirstCandidateContent(response.RootElement);

            var calls = content.TryGetProperty("parts", out var parts)
                ? parts.EnumerateArray().Where(p => p.TryGetProperty("functionCall", out _)).Select(p => p.GetProperty("functionCall")).ToList()
                : [];
            if (calls.Count == 0 || round >= MaxToolRounds) return GeminiApi.Text(content);

            // Echo the model's turn exactly as received, then answer every call in one user turn.
            contents.Add(JsonNode.Parse(content.GetRawText()));
            var results = new JsonArray();
            foreach (var call in calls)
            {
                var name = call.GetProperty("name").GetString()!;
                var args = call.TryGetProperty("args", out var a) ? a.GetRawText() : "{}";
                var output = await handleToolCall(name, args);

                var functionResponse = new JsonObject { ["name"] = name, ["response"] = JsonNode.Parse(output) };
                if (call.TryGetProperty("id", out var id)) functionResponse["id"] = id.GetString();
                results.Add(new JsonObject { ["functionResponse"] = functionResponse });
            }
            contents.Add(new JsonObject { ["role"] = "user", ["parts"] = results });
        }
    }

    /// <summary>Gemini expects the conversation to start with the user and to alternate roles, so adjacent messages are merged.</summary>
    internal static JsonArray BuildContents(IReadOnlyList<ChatMessage> conversation)
    {
        var contents = new JsonArray();
        string? lastRole = null;
        JsonArray? lastParts = null;

        void Add(string role, string text)
        {
            if (role == lastRole && lastParts is not null)
            {
                lastParts.Add(new JsonObject { ["text"] = text });
                return;
            }
            lastParts = new JsonArray(new JsonObject { ["text"] = text });
            contents.Add(new JsonObject { ["role"] = role, ["parts"] = lastParts });
            lastRole = role;
        }

        Add("user", JoinedMarker);
        foreach (var m in conversation)
            Add(m.Speaker == Speaker.Candidate ? "user" : "model", m.Text);
        return contents;
    }
}
