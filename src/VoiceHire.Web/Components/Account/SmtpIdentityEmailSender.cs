using Microsoft.AspNetCore.Identity;
using VoiceHire.Infrastructure.Email;
using VoiceHire.Infrastructure.Identity;

namespace VoiceHire.Web.Components.Account;

/// <summary>Account emails over SMTP. The links arrive already HTML-encoded from the Identity pages.</summary>
internal sealed class SmtpIdentityEmailSender(SmtpMailer mailer, ILogger<SmtpIdentityEmailSender> logger) : IEmailSender<ApplicationUser>
{
    public Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink) =>
        SendAsync(email, "Confirm your VoiceHire account", $"<p>Please confirm your account by <a href=\"{confirmationLink}\">clicking here</a>.</p>");

    public Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink) =>
        SendAsync(email, "Reset your VoiceHire password", $"<p>Reset your password by <a href=\"{resetLink}\">clicking here</a>.</p><p>If you didn't ask for this, you can ignore this email.</p>");

    public Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode) =>
        SendAsync(email, "Reset your VoiceHire password", $"<p>Your password reset code is: {resetCode}</p>");

    private async Task SendAsync(string email, string subject, string html)
    {
        try
        {
            await mailer.SendAsync(email, subject, html);
        }
        catch (Exception ex)
        {
            // An error page here would only appear for addresses that have an account, which reveals who is registered.
            logger.LogError(ex, "Could not send the email '{Subject}'. Check the Email settings.", subject);
        }
    }
}
