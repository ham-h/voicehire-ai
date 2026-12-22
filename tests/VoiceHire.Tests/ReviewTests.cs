using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VoiceHire.Application.Abstractions;
using VoiceHire.Application.Interviews;
using VoiceHire.Application.Reviews;
using VoiceHire.Domain.Entities;
using VoiceHire.Domain.Enums;
using VoiceHire.Infrastructure.Background;
using VoiceHire.Infrastructure.Identity;
using VoiceHire.Infrastructure.Persistence;

namespace VoiceHire.Tests;

public sealed class ReviewTests : IAsyncLifetime
{
    private const string Candidate = "candidate", Reviewer = "reviewer", OtherOrgAdmin = "other-admin";
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly Queue _queue = new();
    private readonly Clock _clock = new(Now);
    private SortableDb _db = null!;
    private InterviewTemplate _template = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = NewDb();
        await _db.Database.EnsureCreatedAsync();
        await DbSeeder.SeedAsync(_db);
        _template = await _db.InterviewTemplates.Include(t => t.Rubrics).SingleAsync();
        var other = new Organization { Name = "Other" };
        _db.Organizations.Add(other);
        foreach (var id in new[] { Candidate, Reviewer, OtherOrgAdmin }) _db.Users.Add(new ApplicationUser { Id = id, UserName = id });
        _db.OrganizationMembers.AddRange(
            new OrganizationMember { OrganizationId = _template.OrganizationId, UserId = Candidate },
            new OrganizationMember { OrganizationId = _template.OrganizationId, UserId = Reviewer, Role = OrganizationRole.Reviewer },
            new OrganizationMember { OrganizationId = other.Id, UserId = OtherOrgAdmin, Role = OrganizationRole.Admin });
        await _db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private SortableDb NewDb() => new(new DbContextOptionsBuilder<VoiceHireDbContext>().UseSqlite(_connection).Options);
    private ReviewService Service() => new(_db, new InterviewAccess(_db), _queue, _clock);

    private async Task<InterviewSession> AddAsync(string candidate = Candidate, decimal? aiScore = null, bool failed = false, bool answered = true, DateTimeOffset? startedAt = null)
    {
        var s = new InterviewSession { OrganizationId = _template.OrganizationId, CandidateId = candidate, TemplateId = _template.Id, RubricId = _template.Rubrics[0].Id, CreatedAt = startedAt ?? Now };
        s.StartTextChat(startedAt ?? Now);
        _db.InterviewSessions.Add(s);
        var turn = new InterviewTurn { SessionId = s.Id, SequenceNo = 1, QuestionText = "Q", Category = "C#" };
        if (answered) turn.AddUtterance(Speaker.Candidate, "An answer", Now);
        _db.InterviewTurns.Add(turn);
        await _db.SaveChangesAsync();
        if (aiScore is not null || failed) s.Complete(Now);
        if (failed) s.MarkEvaluationFailed();
        if (aiScore is { } score)
        {
            s.MarkEvaluated();
            _db.InterviewReports.Add(new InterviewReport { SessionId = s.Id, TotalScore = score, Summary = "" });
        }
        await _db.SaveChangesAsync();
        return s;
    }

    [Fact]
    public async Task Only_reviewers_of_the_organization_see_its_interviews()
    {
        var older = await AddAsync(aiScore: 60, startedAt: Now.AddHours(-1));
        var newer = await AddAsync();

        Assert.Equal([newer.Id, older.Id], (await Service().ListAsync(Reviewer, default)).Select(r => r.Id));
        Assert.Empty(await Service().ListAsync(Candidate, default));
        Assert.Empty(await Service().ListAsync(OtherOrgAdmin, default));
        Assert.False(await Service().IsReviewerAnywhereAsync(Candidate, default));
    }

    [Fact]
    public async Task A_review_keeps_the_ai_score_and_is_audited()
    {
        var s = await AddAsync(aiScore: 60);

        await Service().ReviewAsync(Reviewer, s.Id, 72.5m, "  Good reasoning  ", default);

        var report = await _db.InterviewReports.AsNoTracking().SingleAsync(r => r.SessionId == s.Id);
        Assert.Equal((60m, 72.5m, 72.5m), (report.TotalScore, report.AdjustedScore, report.EffectiveScore));
        Assert.Equal(("Good reasoning", Reviewer, Now), (report.ReviewerNotes, report.ReviewedBy, report.ReviewedAt));
        Assert.Single(await _db.AuditEvents.Where(e => e.Action == "report.reviewed").ToListAsync());
    }

    [Fact]
    public async Task Reviews_are_refused_for_own_interviews_outsiders_and_bad_scores()
    {
        var own = await AddAsync(Reviewer, aiScore: 60);
        var s = await AddAsync(aiScore: 60);

        await Assert.ThrowsAsync<OwnInterviewReviewException>(() => Service().ReviewAsync(Reviewer, own.Id, 100, null, default));
        await Assert.ThrowsAsync<InterviewNotFoundException>(() => Service().ReviewAsync(Candidate, s.Id, 100, null, default));
        await Assert.ThrowsAsync<InterviewNotFoundException>(() => Service().ReviewAsync(OtherOrgAdmin, s.Id, 100, null, default));
        await Assert.ThrowsAsync<ArgumentException>(() => Service().ReviewAsync(Reviewer, s.Id, 101, null, default));
    }

    [Fact]
    public async Task Agreement_counts_an_empty_score_as_agreeing_with_the_ai()
    {
        await Service().ReviewAsync(Reviewer, (await AddAsync(aiScore: 60)).Id, 70, null, default);
        await Service().ReviewAsync(Reviewer, (await AddAsync(aiScore: 80)).Id, null, null, default);
        await AddAsync(aiScore: 10); // not reviewed, so not counted

        Assert.Equal(new ScoreAgreement(2, 5, 10), ScoreAgreement.From(await Service().ListAsync(Reviewer, default)));
        Assert.Null(ScoreAgreement.From([]));
    }

    [Fact]
    public async Task Failed_scoring_can_be_retried_by_the_candidate_but_only_once_per_failure()
    {
        var s = await AddAsync(failed: true);

        await Assert.ThrowsAsync<InterviewNotFoundException>(() => Service().RetryScoringAsync(OtherOrgAdmin, s.Id, default));
        await Service().RetryScoringAsync(Candidate, s.Id, default);
        await Assert.ThrowsAsync<InterviewStateException>(() => Service().RetryScoringAsync(Candidate, s.Id, default));

        Assert.Equal([s.Id], _queue.Items);
        Assert.Equal(InterviewStatus.Completed, s.Status);
    }

    [Fact]
    public async Task Interviews_left_open_are_closed_after_the_time_limit_and_grace()
    {
        var limit = TimeSpan.FromMinutes(_template.MaxDurationMinutes) + StaleInterviewCloser.Grace;
        var answered = await AddAsync(startedAt: Now - limit);
        var empty = await AddAsync(startedAt: Now - limit, answered: false);
        var current = await AddAsync(startedAt: Now - limit + TimeSpan.FromMinutes(1));
        await using var services = new ServiceCollection()
            .AddScoped<VoiceHireDbContext>(_ => NewDb())
            .AddScoped<IAppDbContext>(sp => sp.GetRequiredService<VoiceHireDbContext>())
            .AddSingleton<IReportQueue>(_queue)
            .AddSingleton<IInterviewEvents, InterviewEvents>()
            .AddSingleton<TimeProvider>(_clock)
            .AddScoped<InterviewAccess>()
            .AddScoped<InterviewOrchestrator>()
            .BuildServiceProvider();

        var closer = new StaleInterviewCloser(services.GetRequiredService<IServiceScopeFactory>(), _clock, NullLogger<StaleInterviewCloser>.Instance);
        Assert.Equal(2, await closer.CloseStaleAsync(default));

        var status = await _db.InterviewSessions.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Status);
        Assert.Equal(InterviewStatus.Completed, status[answered.Id]);
        Assert.Equal(InterviewStatus.Abandoned, status[empty.Id]);
        Assert.Equal(InterviewStatus.InProgress, status[current.Id]);
        Assert.Equal([answered.Id], _queue.Items);
    }

    /// <summary>SQLite can't sort DateTimeOffset, so store it as a number here.</summary>
    private sealed class SortableDb(DbContextOptions<VoiceHireDbContext> options) : VoiceHireDbContext(options)
    {
        protected override void ConfigureConventions(ModelConfigurationBuilder builder) =>
            builder.Properties<DateTimeOffset>().HaveConversion<DateTimeOffsetToBinaryConverter>();
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class Queue : IReportQueue
    {
        public List<Guid> Items { get; } = [];
        public ValueTask EnqueueAsync(Guid sessionId, CancellationToken cancellationToken = default)
        {
            Items.Add(sessionId);
            return ValueTask.CompletedTask;
        }
    }
}
