using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VoiceHire.Application.Interviews;
using VoiceHire.Domain.Enums;
using VoiceHire.Infrastructure.Persistence;

namespace VoiceHire.Infrastructure.Background;

/// <summary>
/// Ends interviews the candidate left open past the time limit. With answers they are scored;
/// without any they become Abandoned.
/// </summary>
public sealed class StaleInterviewCloser(IServiceScopeFactory scopeFactory, TimeProvider clock, ILogger<StaleInterviewCloser> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    /// <summary>Leaves time for the normal ending (closing message, late transcripts) to happen first.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        do
        {
            try
            {
                await CloseStaleAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not close stale interviews");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task<int> CloseStaleAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<VoiceHireDbContext>();
        var orchestrator = scope.ServiceProvider.GetRequiredService<InterviewOrchestrator>();

        var live = await db.InterviewSessions
            .Where(s => s.Status == InterviewStatus.InProgress && s.StartedAt != null)
            .Select(s => new { s.Id, s.StartedAt, s.Template.MaxDurationMinutes })
            .ToListAsync(ct);

        var now = clock.GetUtcNow();
        var stale = live.Where(s => now - s.StartedAt!.Value >= TimeSpan.FromMinutes(s.MaxDurationMinutes) + Grace).ToList();
        foreach (var s in stale) await orchestrator.FinishAsync(s.Id, ct);
        if (stale.Count > 0) logger.LogInformation("Closed {Count} interview(s) left open past the time limit", stale.Count);
        return stale.Count;
    }
}
