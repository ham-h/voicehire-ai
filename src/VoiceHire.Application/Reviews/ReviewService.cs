using Microsoft.EntityFrameworkCore;
using VoiceHire.Application.Abstractions;
using VoiceHire.Application.Interviews;
using VoiceHire.Domain.Entities;
using VoiceHire.Domain.Enums;

namespace VoiceHire.Application.Reviews;

/// <summary>What reviewers and admins can do with their organizations' interviews.</summary>
public class ReviewService(IAppDbContext db, InterviewAccess access, IReportQueue reportQueue, TimeProvider clock)
{
    public const int MaxListed = 200;
    public const int MaxNotesLength = 4000;

    public Task<bool> IsReviewerAnywhereAsync(string userId, CancellationToken ct) => ReviewedOrganizations(userId).AnyAsync(ct);

    /// <summary>The newest interviews in the organizations this user reviews.</summary>
    public Task<List<ReviewRow>> ListAsync(string userId, CancellationToken ct)
    {
        var orgIds = ReviewedOrganizations(userId);
        return db.InterviewSessions.AsNoTracking()
            .Where(s => orgIds.Contains(s.OrganizationId))
            .OrderByDescending(s => s.CreatedAt)
            .Take(MaxListed)
            .Select(s => new ReviewRow(
                s.Id, s.CandidateId, s.TemplateId, s.Template.Title, s.CreatedAt, s.Status,
                s.Report == null ? null : s.Report.TotalScore,
                s.Report == null ? null : s.Report.AdjustedScore,
                s.Report != null && s.Report.NeedsHumanReview,
                s.Report == null ? null : s.Report.ReviewedAt))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Records a review. A null score means the reviewer agrees with the AI's score, which is always kept.
    /// </summary>
    public async Task ReviewAsync(string userId, Guid sessionId, decimal? adjustedScore, string? notes, CancellationToken ct)
    {
        var session = await db.InterviewSessions.Include(s => s.Report).FirstOrDefaultAsync(s => s.Id == sessionId, ct);
        if (session?.Report is null || !await access.IsReviewerAsync(userId, session.OrganizationId, ct))
            throw new InterviewNotFoundException();
        if (session.CandidateId == userId) throw new OwnInterviewReviewException();
        if (adjustedScore is < 0 or > 100) throw new ArgumentException("The score must be between 0 and 100.");
        notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        if (notes?.Length > MaxNotesLength) throw new ArgumentException($"Notes are limited to {MaxNotesLength} characters.");

        session.Report.AdjustedScore = adjustedScore;
        session.Report.ReviewerNotes = notes;
        session.Report.ReviewedBy = userId;
        session.Report.ReviewedAt = clock.GetUtcNow();
        Audit(session, userId, "report.reviewed");
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Scores a failed interview again. Answers that were already scored are kept.</summary>
    public async Task RetryScoringAsync(string userId, Guid sessionId, CancellationToken ct)
    {
        var session = await db.InterviewSessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct);
        if (session is null || !await access.CanViewAsync(userId, session, ct)) throw new InterviewNotFoundException();

        session.RetryEvaluation();
        Audit(session, userId, "report.retried");
        await db.SaveChangesAsync(ct);
        await reportQueue.EnqueueAsync(session.Id, ct);
    }

    private IQueryable<Guid> ReviewedOrganizations(string userId) => db.OrganizationMembers
        .Where(m => m.UserId == userId && (m.Role == OrganizationRole.Reviewer || m.Role == OrganizationRole.Admin))
        .Select(m => m.OrganizationId);

    private void Audit(InterviewSession session, string userId, string action) =>
        db.AuditEvents.Add(new AuditEvent { OrganizationId = session.OrganizationId, ActorUserId = userId, Action = action, EntityId = session.Id.ToString() });
}

public sealed record ReviewRow(
    Guid Id, string CandidateId, Guid TemplateId, string Title, DateTimeOffset CreatedAt, InterviewStatus Status,
    decimal? AiScore, decimal? AdjustedScore, bool NeedsHumanReview, DateTimeOffset? ReviewedAt);

/// <summary>How closely the AI's scores match the people who reviewed them.</summary>
public sealed record ScoreAgreement(int Reviewed, decimal AverageDifference, decimal LargestDifference)
{
    public static ScoreAgreement? From(IEnumerable<ReviewRow> rows)
    {
        var differences = rows
            .Where(r => r.ReviewedAt is not null && r.AiScore is not null)
            .Select(r => Math.Abs((r.AdjustedScore ?? r.AiScore!.Value) - r.AiScore!.Value))
            .ToList();
        return differences.Count == 0 ? null : new(differences.Count, Math.Round(differences.Average(), 1), differences.Max());
    }
}

public class OwnInterviewReviewException() : InvalidOperationException("You can't review your own interview.");
