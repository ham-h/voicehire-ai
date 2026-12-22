using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using VoiceHire.Web.Endpoints;

namespace VoiceHire.Web;

public static class RequestLimits
{
    /// <summary>Per IP address. Offices share one address, so this is higher than one person needs.</summary>
    public const int AccountPostsPerWindow = 20;
    private static readonly TimeSpan AccountWindow = TimeSpan.FromMinutes(5);

    private static readonly string[] AccountPaths =
    [
        "/Account/Login", "/Account/LoginWith2fa", "/Account/LoginWithRecoveryCode", "/Account/Register",
        "/Account/ForgotPassword", "/Account/ResetPassword", "/Account/ResendEmailConfirmation"
    ];

    public static void Configure(RateLimiterOptions options)
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.OnRejected = WriteRejectionAsync;

        // Each realtime connection costs money: cap how often one user can open one.
        options.AddPolicy(InterviewEndpoints.RealtimeRateLimitPolicy, context => PerUser(context, 6, TimeSpan.FromMinutes(10)));
        // Each chat message is a model call: a generous cap that still stops runaway scripts.
        options.AddPolicy(InterviewEndpoints.ChatRateLimitPolicy, context => PerUser(context, ChatThrottle.MessagesPerMinute, TimeSpan.FromMinutes(1)));

        // Account lockout protects one account; this slows someone trying many accounts from one address.
        options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            HttpMethods.IsPost(context.Request.Method) && AccountPaths.Any(p => context.Request.Path.Equals(p, StringComparison.OrdinalIgnoreCase))
                ? RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = AccountPostsPerWindow, Window = AccountWindow })
                : RateLimitPartition.GetNoLimiter("unlimited"));
    }

    private static RateLimitPartition<string> PerUser(HttpContext context, int permits, TimeSpan window) =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = window });

    private static async ValueTask WriteRejectionAsync(OnRejectedContext context, CancellationToken ct)
    {
        const string message = "Too many attempts. Please wait a few minutes and try again.";
        var response = context.HttpContext.Response;
        // A body is written so the status-code page doesn't replace this with "not found".
        if (context.HttpContext.Request.Path.StartsWithSegments("/api"))
            await response.WriteAsJsonAsync(new ProblemDetails { Status = StatusCodes.Status429TooManyRequests, Title = message }, ct);
        else
            await response.WriteAsync(message, ct);
    }
}

/// <summary>The chat limit for the Blazor page, which calls the chat service directly and so skips the API's limits.</summary>
public sealed class ChatThrottle : IDisposable
{
    public const int MessagesPerMinute = 20;

    private readonly PartitionedRateLimiter<string> limiter = PartitionedRateLimiter.Create<string, string>(userId =>
        RateLimitPartition.GetFixedWindowLimiter(userId, _ => new FixedWindowRateLimiterOptions { PermitLimit = MessagesPerMinute, Window = TimeSpan.FromMinutes(1) }));

    public bool TryAcquire(string userId)
    {
        using var lease = limiter.AttemptAcquire(userId);
        return lease.IsAcquired;
    }

    public void Dispose() => limiter.Dispose();
}
