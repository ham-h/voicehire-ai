using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using VoiceHire.Application.Abstractions;
using VoiceHire.Domain.Enums;

namespace VoiceHire.Infrastructure.AI;

/// <summary>
/// Text-chat interviewer on the Responses API. Uses the same function tools as the realtime
/// interviewer; tool calls are resolved server-side and sent back with previous_response_id.
/// </summary>
public class OpenAiTextInterviewModel(HttpClient http, IOptions<OpenAiOptions> options) : ITextInterviewModel
{
    private const int MaxToolRounds = 4;

    public async Task<string> RespondAsync(
        string instructions,
        IReadOnlyList<ChatMessage> conversation,
        Func<string, string, Task<string>> handleToolCall,
        CancellationToken cancellationToken)
    {
        var input = conversation
            .Select(m => (object)new { role = m.Speaker == Speaker.Candidate ? "user" : "assistant", content = m.Text })
            .ToList();
        if (input.Count == 0)
            input.Add(new { role = "user", content = "(The candidate has joined the chat.)" });

        using var first = await SendAsync(new
        {
            model = options.Value.TextInterviewModel,
            instructions,
            input,
            tools = InterviewTools.Definitions,
            tool_choice = "auto"
        }, cancellationToken);

        var response = first.RootElement.Clone();
        for (var round = 0; round < MaxToolRounds; round++)
        {
            var calls = response.GetProperty("output").EnumerateArray()
                .Where(i => i.GetProperty("type").GetString() == "function_call")
                .ToList();
            if (calls.Count == 0) return OutputText(response);

            var outputs = new List<object>();
            foreach (var call in calls)
            {
                var result = await handleToolCall(call.GetProperty("name").GetString()!, call.GetProperty("arguments").GetString() ?? "{}");
                outputs.Add(new { type = "function_call_output", call_id = call.GetProperty("call_id").GetString(), output = result });
            }

            // Instructions are not inherited through previous_response_id, so they are sent again.
            using var next = await SendAsync(new
            {
                model = options.Value.TextInterviewModel,
                instructions,
                previous_response_id = response.GetProperty("id").GetString(),
                input = outputs,
                tools = InterviewTools.Definitions,
                tool_choice = "auto"
            }, cancellationToken);
            response = next.RootElement.Clone();
        }

        return OutputText(response);
    }

    private Task<JsonDocument> SendAsync(object body, CancellationToken ct) =>
        OpenAiResponses.PostAsync(http, body, options.Value.TextInterviewModel, ct);

    private static string OutputText(JsonElement response) => string.Join("\n",
        response.GetProperty("output").EnumerateArray()
            .Where(i => i.GetProperty("type").GetString() == "message")
            .SelectMany(i => i.GetProperty("content").EnumerateArray())
            .Where(c => c.GetProperty("type").GetString() == "output_text")
            .Select(c => c.GetProperty("text").GetString()));
}
