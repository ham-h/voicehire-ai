using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VoiceHire.Application.Abstractions;
using VoiceHire.Application.Interviews;
using VoiceHire.Domain.Entities;
using VoiceHire.Domain.Enums;
using VoiceHire.Infrastructure.Background;
using VoiceHire.Infrastructure.Identity;
using VoiceHire.Infrastructure.Persistence;

namespace VoiceHire.Tests;

public sealed class TextInterviewTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private VoiceHireDbContext _db = null!;
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 10, 26, 9, 0, 0, TimeSpan.Zero));
    private readonly RecordingQueue _queue = new();
    private Guid _templateId;
    private const string CandidateId = "candidate-1";

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = new VoiceHireDbContext(new DbContextOptionsBuilder<VoiceHireDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
        await DbSeeder.SeedAsync(_db);
        _db.Users.Add(new ApplicationUser { Id = CandidateId, UserName = "c" });
        _db.OrganizationMembers.Add(new OrganizationMember { OrganizationId = (await _db.Organizations.SingleAsync()).Id, UserId = CandidateId });
        await _db.SaveChangesAsync();
        _templateId = (await _db.InterviewTemplates.SingleAsync()).Id;
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private InterviewOrchestrator Orchestrator() =>
        new(_db, new InterviewAccess(_db), _queue, new InterviewEvents(), _clock);

    private TextInterviewService Service(ScriptedModel model) => new(_db, Orchestrator(), model, _clock);

    private async Task<Guid> NewSessionAsync() => (await Orchestrator().CreateSessionAsync(CandidateId, _templateId, default)).Id;

    [Fact]
    public async Task Start_asks_the_first_question_from_the_bank_and_fixes_the_mode()
    {
        var service = Service(ScriptedModel.AsksNextQuestion("none"));
        var id = await NewSessionAsync();

        var state = await service.StartAsync(CandidateId, id, default);

        var message = Assert.Single(state.Messages);
        Assert.Equal(Speaker.Interviewer, message.Speaker);
        Assert.Equal(1, state.QuestionNumber);
        var turn = await _db.InterviewTurns.SingleAsync(t => t.SessionId == id);
        Assert.Contains(turn.QuestionText, message.Text);

        var session = await _db.InterviewSessions.SingleAsync(s => s.Id == id);
        Assert.Equal(InterviewMode.Text, session.Mode);
        Assert.Throws<InterviewStateException>(() => session.AttachRealtimeCall("rtc_x", _clock.GetUtcNow()));
    }

    [Fact]
    public async Task Start_asks_the_first_question_itself_when_the_model_only_greets()
    {
        var service = Service(new ScriptedModel((_, _) => Task.FromResult("Hello and welcome!")));
        var id = await NewSessionAsync();

        var state = await service.StartAsync(CandidateId, id, default);

        var turn = await _db.InterviewTurns.SingleAsync(t => t.SessionId == id);
        Assert.StartsWith("Hello and welcome!", state.Messages[0].Text);
        Assert.EndsWith(turn.QuestionText, state.Messages[0].Text);
    }

    [Fact]
    public async Task Answers_are_saved_on_the_question_they_answer_and_end_interview_queues_the_report()
    {
        var id = await NewSessionAsync();
        await Service(ScriptedModel.AsksNextQuestion("none")).StartAsync(CandidateId, id, default);

        await Service(ScriptedModel.AsksNextQuestion("strong")).SendAsync(CandidateId, id, "DI injects dependencies through constructors.", default);
        var state = await Service(ScriptedModel.Ends()).SendAsync(CandidateId, id, "Please stop the interview.", default);

        var turns = await _db.InterviewTurns.Where(t => t.SessionId == id).OrderBy(t => t.SequenceNo).ToListAsync();
        Assert.Equal(2, turns.Count);
        Assert.Contains(turns[0].Utterances, u => u.Speaker == Speaker.Candidate && u.Text.StartsWith("DI injects"));
        Assert.Contains(turns[1].Utterances, u => u.Speaker == Speaker.Candidate && u.Text == "Please stop the interview.");
        Assert.Equal(AnswerSignal.Strong, turns[0].InterviewerSignal);

        Assert.False(state.IsLive);
        Assert.Equal(InterviewStatus.Completed, state.Status);
        Assert.Equal("Goodbye!", state.Messages[^1].Text);
        Assert.Equal([id], _queue.Items);
    }

    [Fact]
    public async Task Time_limit_is_enforced_by_the_server_without_calling_the_model()
    {
        var id = await NewSessionAsync();
        await Service(ScriptedModel.AsksNextQuestion("none")).StartAsync(CandidateId, id, default);
        _clock.Advance(TimeSpan.FromMinutes(21));

        var model = new ScriptedModel((_, _) => throw new InvalidOperationException("The model must not be called."));
        var state = await Service(model).SendAsync(CandidateId, id, "late answer", default);

        Assert.False(state.IsLive);
        Assert.Contains("time limit", state.Messages[^1].Text);
    }

    [Fact]
    public async Task Rejects_other_users_empty_and_oversized_messages()
    {
        var id = await NewSessionAsync();
        var service = Service(ScriptedModel.AsksNextQuestion("none"));
        await service.StartAsync(CandidateId, id, default);

        await Assert.ThrowsAsync<InterviewNotFoundException>(() => service.SendAsync("someone-else", id, "hi", default));
        await Assert.ThrowsAsync<ArgumentException>(() => service.SendAsync(CandidateId, id, "   ", default));
        await Assert.ThrowsAsync<ArgumentException>(() => service.SendAsync(CandidateId, id, new string('x', TextInterviewService.MaxMessageLength + 1), default));
    }

    [Fact]
    public async Task A_failed_text_start_leaves_the_interview_free_to_start_by_voice()
    {
        var id = await NewSessionAsync();
        var failing = Service(new ScriptedModel((_, _) => throw new HttpRequestException("401 Unauthorized")));

        await Assert.ThrowsAsync<HttpRequestException>(() => failing.StartAsync(CandidateId, id, default));

        var session = await _db.InterviewSessions.SingleAsync(s => s.Id == id);
        Assert.False(session.HasStarted);
        Assert.Equal(InterviewStatus.Created, session.Status);
        session.AttachRealtimeCall("rtc_1", _clock.GetUtcNow()); // does not throw
        Assert.Equal(InterviewMode.Voice, session.Mode);
    }

    [Fact]
    public async Task Resuming_shows_a_question_whose_message_was_never_saved()
    {
        var id = await NewSessionAsync();
        var orchestrator = Orchestrator();
        var session = (await orchestrator.LoadAsync(id, default))!;
        session.StartTextChat(_clock.GetUtcNow());
        await _db.SaveChangesAsync();
        var first = await orchestrator.GetNextQuestionAsync(id, null, default); // chosen, but no message saved

        var state = await Service(new ScriptedModel((_, _) => throw new InvalidOperationException("not called"))).StartAsync(CandidateId, id, default);

        Assert.Equal(first.Question, Assert.Single(state.Messages).Text);
    }

    [Fact]
    public async Task Voice_interviews_cannot_be_continued_as_text()
    {
        var id = await NewSessionAsync();
        var orchestrator = Orchestrator();
        await orchestrator.AttachRealtimeCallAsync((await orchestrator.LoadAsync(id, default))!, "rtc_1", default);

        await Assert.ThrowsAsync<InterviewStateException>(() => Service(ScriptedModel.AsksNextQuestion("none")).StartAsync(CandidateId, id, default));
    }

    /// <summary>Stands in for the language model: runs a script that may call the interview tools.</summary>
    private sealed class ScriptedModel(Func<IReadOnlyList<ChatMessage>, Func<string, string, Task<string>>, Task<string>> script) : ITextInterviewModel
    {
        public Task<string> RespondAsync(string instructions, IReadOnlyList<ChatMessage> conversation, Func<string, string, Task<string>> handleToolCall, CancellationToken cancellationToken) =>
            script(conversation, handleToolCall);

        public static ScriptedModel AsksNextQuestion(string previousAnswer) => new(async (_, tools) =>
        {
            var output = await tools("get_next_question", JsonSerializer.Serialize(new { previous_answer = previousAnswer }));
            using var doc = JsonDocument.Parse(output);
            return $"Next question: {doc.RootElement.GetProperty("question").GetString()}";
        });

        public static ScriptedModel Ends() => new(async (_, tools) =>
        {
            await tools("end_interview", """{"reason":"candidate asked to stop"}""");
            return "Goodbye!";
        });
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class RecordingQueue : IReportQueue
    {
        public List<Guid> Items { get; } = [];
        public ValueTask EnqueueAsync(Guid sessionId, CancellationToken cancellationToken = default)
        {
            Items.Add(sessionId);
            return ValueTask.CompletedTask;
        }
    }
}
