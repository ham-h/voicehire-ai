using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VoiceHire.Application.Abstractions;
using VoiceHire.Domain.Entities;
using VoiceHire.Domain.Enums;

namespace VoiceHire.Application.Interviews;

/// <summary>
/// Text-chat interviews for candidates without a microphone. Everything runs on the server:
/// the candidate's message is saved, the model replies, and questions still come only from
/// <see cref="InterviewOrchestrator"/>, so limits, adaptivity and scoring match voice interviews.
/// </summary>
public class TextInterviewService(
    IAppDbContext db,
    InterviewOrchestrator orchestrator,
    ITextInterviewModel model,
    TimeProvider clock)
{
    public const int MaxMessageLength = 4000;
    private const string TimeUpMessage = "We've reached the time limit for this interview. Thank you for your answers. Your report will be ready shortly.";

    /// <summary>Starts or resumes the chat. Generates the opening message the first time.</summary>
    public async Task<TextChatState> StartAsync(string userId, Guid sessionId, CancellationToken ct)
    {
        var session = await LoadOwnAsync(userId, sessionId, ct);
        session.StartTextChat(clock.GetUtcNow());
        await db.SaveChangesAsync(ct);

        if (session.Turns.Count == 0)
        {
            // The opening message is attached to the first question's turn once the model asks for it.
            string opening;
            try
            {
                opening = await RespondAsync(session.Id, ct);
            }
            catch
            {
                session.RevertUnusedTextStart();
                await db.SaveChangesAsync(CancellationToken.None);
                throw;
            }

            // If the model only greeted without asking for a question, ask the first one ourselves,
            // otherwise the greeting has no turn to belong to and the chat would stall.
            if (await orchestrator.CurrentTurnNumberAsync(session.Id, ct) is null)
            {
                var first = await orchestrator.GetNextQuestionAsync(session.Id, null, ct);
                if (!first.InterviewOver) opening = $"{opening}\n\n{first.Question}";
            }
            await orchestrator.RecordUtteranceAsync(session.Id, null, Speaker.Interviewer, opening, ct);
        }
        else if (session.CurrentTurn is { } current && !current.Utterances.Any(u => u.Speaker == Speaker.Interviewer))
        {
            // A question was chosen but its message was never saved (e.g. the server restarted mid-reply):
            // show it now rather than leaving the candidate in an empty chat.
            await orchestrator.RecordUtteranceAsync(session.Id, current.SequenceNo, Speaker.Interviewer, current.QuestionText, ct);
        }

        return await StateAsync(session.Id, ct);
    }

    public async Task<TextChatState> SendAsync(string userId, Guid sessionId, string message, CancellationToken ct)
    {
        message = message.Trim();
        if (message.Length == 0) throw new ArgumentException("Message is empty.", nameof(message));
        if (message.Length > MaxMessageLength) throw new ArgumentException($"Messages are limited to {MaxMessageLength} characters.", nameof(message));

        var session = await LoadOwnAsync(userId, sessionId, ct);
        if (!session.IsLive) return await StateAsync(session.Id, ct);
        if (session.Mode != InterviewMode.Text || !session.HasStarted)
            throw new InterviewStateException("This interview is not a text chat.");

        await orchestrator.RecordUtteranceAsync(session.Id, null, Speaker.Candidate, message, ct);

        if (session.HasExceededDuration(clock.GetUtcNow(), session.Template.MaxDurationMinutes))
        {
            await orchestrator.RecordUtteranceAsync(session.Id, null, Speaker.Interviewer, TimeUpMessage, ct);
            await orchestrator.FinishAsync(session.Id, ct);
            return await StateAsync(session.Id, ct);
        }

        var reply = await RespondAsync(session.Id, ct);
        await orchestrator.RecordUtteranceAsync(session.Id, null, Speaker.Interviewer, reply, ct);
        return await StateAsync(session.Id, ct);
    }

    public async Task<TextChatState> GetStateAsync(string userId, Guid sessionId, CancellationToken ct)
    {
        await LoadOwnAsync(userId, sessionId, ct);
        return await StateAsync(sessionId, ct);
    }

    private async Task<string> RespondAsync(Guid sessionId, CancellationToken ct)
    {
        var session = await orchestrator.LoadAsync(sessionId, ct) ?? throw new InterviewNotFoundException();
        var conversation = session.Turns
            .OrderBy(t => t.SequenceNo)
            .SelectMany(t => t.Utterances)
            .Select(u => new ChatMessage(u.Speaker, u.Text))
            .ToList();

        // Tool calls change the current question, so the instructions are rebuilt per model call.
        var reply = await model.RespondAsync(
            InterviewerInstructions.Build(session),
            conversation,
            (name, args) => HandleToolCallAsync(sessionId, name, args, ct),
            ct);

        return string.IsNullOrWhiteSpace(reply) ? "Sorry, could you say that again?" : reply.Trim();
    }

    private async Task<string> HandleToolCallAsync(Guid sessionId, string name, string arguments, CancellationToken ct)
    {
        switch (name)
        {
            case "get_next_question":
                using (var args = JsonDocument.Parse(arguments))
                {
                    var signal = args.RootElement.TryGetProperty("previous_answer", out var p) ? ParseSignal(p.GetString()) : null;
                    var next = await orchestrator.GetNextQuestionAsync(sessionId, signal, ct);
                    return JsonSerializer.Serialize(next.InterviewOver
                        ? new { interview_over = true, reason = next.Reason } as object
                        : new { interview_over = false, question = next.Question, category = next.Category, question_number = next.Number, total_questions = next.Max });
                }
            case "end_interview":
                await orchestrator.FinishAsync(sessionId, ct);
                return """{"ended":true,"instruction":"Thank the candidate and say goodbye in one or two sentences. Do not mention scores."}""";
            default:
                return JsonSerializer.Serialize(new { error = $"Unknown tool '{name}'." });
        }
    }

    private static AnswerSignal? ParseSignal(string? value) => value switch
    {
        "strong" => AnswerSignal.Strong,
        "partial" => AnswerSignal.Partial,
        "weak" => AnswerSignal.Weak,
        "no_answer" => AnswerSignal.NoAnswer,
        _ => null
    };

    private async Task<InterviewSession> LoadOwnAsync(string userId, Guid sessionId, CancellationToken ct)
    {
        var session = await orchestrator.LoadAsync(sessionId, ct);
        if (session is null || session.CandidateId != userId) throw new InterviewNotFoundException();
        return session;
    }

    private async Task<TextChatState> StateAsync(Guid sessionId, CancellationToken ct)
    {
        var session = await db.InterviewSessions.AsNoTracking()
            .Include(s => s.Template)
            .Include(s => s.Turns)
            .FirstAsync(s => s.Id == sessionId, ct);

        var messages = session.Turns
            .OrderBy(t => t.SequenceNo)
            .SelectMany(t => t.Utterances)
            .Select(u => new ChatMessage(u.Speaker, u.Text))
            .ToList();

        return new TextChatState(messages, session.Turns.Count, session.Template.MaxQuestions, session.IsLive, session.Status);
    }
}

public sealed record TextChatState(
    IReadOnlyList<ChatMessage> Messages,
    int QuestionNumber,
    int MaxQuestions,
    bool IsLive,
    InterviewStatus Status);
