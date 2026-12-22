using System.Net;
using System.Net.Sockets;
using System.Text;
using MailKit.Security;
using Microsoft.Extensions.Options;
using VoiceHire.Infrastructure.Email;

namespace VoiceHire.Tests;

public sealed class SmtpMailerTests
{
    [Fact]
    public async Task Sends_the_message_to_the_configured_server()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var received = ReceiveOneAsync(listener);
        var mailer = new SmtpMailer(Options.Create(new EmailOptions
        {
            Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port, Security = SecureSocketOptions.None, FromAddress = "noreply@example.com"
        }));

        await mailer.SendAsync("candidate@example.com", "Reset your password", "<a href=\"https://example.com/reset\">here</a>");

        var session = await received.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("MAIL FROM:<noreply@example.com>", session);
        Assert.Contains("RCPT TO:<candidate@example.com>", session);
        Assert.Contains("Subject: Reset your password", session);
        Assert.Contains("https://example.com/reset", session);
    }

    [Fact]
    public async Task Refuses_to_send_without_encryption_by_default()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = ReceiveOneAsync(listener);
        var mailer = new SmtpMailer(Options.Create(new EmailOptions
        {
            Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port, FromAddress = "noreply@example.com", Username = "u", Password = "p"
        }));

        await Assert.ThrowsAsync<NotSupportedException>(() => mailer.SendAsync("candidate@example.com", "s", "b"));
    }

    [Theory]
    [InlineData(null, "a@example.com", false)]
    [InlineData("smtp.example.com", null, false)]
    [InlineData("smtp.example.com", "a@example.com", true)]
    public void Needs_a_host_and_a_from_address(string? host, string? from, bool configured) =>
        Assert.Equal(configured, new EmailOptions { Host = host, FromAddress = from }.IsConfigured);

    /// <summary>Just enough SMTP to accept one message.</summary>
    private static async Task<string> ReceiveOneAsync(TcpListener listener)
    {
        using var client = await listener.AcceptTcpClientAsync();
        using var reader = new StreamReader(client.GetStream(), Encoding.UTF8);
        await using var writer = new StreamWriter(client.GetStream()) { NewLine = "\r\n", AutoFlush = true };
        var log = new StringBuilder();
        await writer.WriteLineAsync("220 test");
        var inData = false;
        while (await reader.ReadLineAsync() is { } line)
        {
            log.AppendLine(line);
            if (inData)
            {
                if (line != ".") continue;
                inData = false;
            }
            else if (line == "DATA")
            {
                inData = true;
                await writer.WriteLineAsync("354 go");
                continue;
            }
            else if (line == "QUIT")
            {
                await writer.WriteLineAsync("221 bye");
                break;
            }
            await writer.WriteLineAsync("250 ok");
        }
        return log.ToString();
    }
}
