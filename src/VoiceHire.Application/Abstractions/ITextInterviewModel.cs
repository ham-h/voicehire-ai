using VoiceHire.Domain.Enums;

namespace VoiceHire.Application.Abstractions;

/// <summary>
/// The language model behind text-chat interviews. It sees the conversation and may call the
/// interview tools; <paramref name="handleToolCall"/> runs them on the server and returns their JSON output.
/// </summary>
public interface ITextInterviewModel
{
    Task<string> RespondAsync(
        string instructions,
        IReadOnlyList<ChatMessage> conversation,
        Func<string, string, Task<string>> handleToolCall,
        CancellationToken cancellationToken);
}

public sealed record ChatMessage(Speaker Speaker, string Text);
