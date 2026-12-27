using System.Net;
using System.Net.Sockets;
using Bayubai.Identity.Email;
using Microsoft.Extensions.Options;

namespace Bayubai.Identity.Tests;

public class SmtpEmailSenderTests
{
    [Fact]
    public async Task Refused_recipient_is_not_named_in_the_exception()
    {
        const string Recipient = "parent@example.test";
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = RefuseRecipientsAsync(listener);
        var sender = new SmtpEmailSender(Options.Create(new EmailOptions { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port }));

        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            sender.SendAsync(new EmailMessage(Recipient, "Subject", "Body"), CancellationToken.None));

        error.Message.ShouldContain("550");
        error.ToString().ShouldNotContain(Recipient);
        await server;
    }

    // Real servers quote the refused address in their reply.
    private static async Task RefuseRecipientsAsync(TcpListener listener)
    {
        using var peer = await listener.AcceptTcpClientAsync();
        await using var stream = peer.GetStream();
        using var reader = new StreamReader(stream);
        await using var writer = new StreamWriter(stream) { NewLine = "\r\n", AutoFlush = true };
        await writer.WriteLineAsync("220 test");
        while (await reader.ReadLineAsync() is { } command)
        {
            await writer.WriteLineAsync(command.StartsWith("RCPT TO:", StringComparison.Ordinal)
                ? $"550 5.1.1 {command["RCPT TO:".Length..]} unknown user"
                : "250 ok");
        }
    }
}
