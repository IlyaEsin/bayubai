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

    // Stands for a mail server that is slow to answer for this recipient, until Released is set.
    public SlowRecipient? Slow { get; set; }

    public IReadOnlyList<EmailMessage> SentTo(string address) => _sent.Where(message => message.To == address).ToList();

    public string LatestTokenFor(string address) => TokenPattern().Match(SentTo(address)[^1].TextBody).Groups[1].Value;

    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        if (message.To == FailingAddress)
        {
            throw new EmailNotSentException("The mail server is down.");
        }

        if (Slow is { } slow && message.To == slow.Address)
        {
            slow.Reached.TrySetResult();
            await slow.Released.Task.WaitAsync(cancellationToken);
        }

        _sent.Enqueue(message);
        if (message.To == LostReplyAddress)
        {
            throw new IOException("The connection was lost.");
        }
    }

    internal sealed record SlowRecipient(string Address)
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [GeneratedRegex("token=([A-Za-z0-9_-]+)")]
    private static partial Regex TokenPattern();
}
