using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Bayubai.Identity.Email;

namespace Bayubai.Api.IntegrationTests.Infrastructure;

internal sealed partial class FakeEmailSender : IEmailSender
{
    private readonly ConcurrentQueue<EmailMessage> _sent = new();

    // Stands for a mail server that is down for this recipient.
    public string? FailingAddress { get; set; }

    // Stands for a connection lost after the mail server took the message for this recipient.
    public string? LostReplyAddress { get; set; }

    public IReadOnlyList<EmailMessage> SentTo(string address) => _sent.Where(message => message.To == address).ToList();

    public string LatestTokenFor(string address) => TokenPattern().Match(SentTo(address)[^1].TextBody).Groups[1].Value;

    public Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        if (message.To == FailingAddress)
        {
            throw new EmailNotSentException("The mail server is down.");
        }

        _sent.Enqueue(message);
        return message.To == LostReplyAddress ? Task.FromException(new IOException("The connection was lost.")) : Task.CompletedTask;
    }

    [GeneratedRegex("token=([A-Za-z0-9_-]+)")]
    private static partial Regex TokenPattern();
}
