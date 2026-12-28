using System.Net;
using System.Net.Sockets;
using Bayubai.Identity.Email;
using Microsoft.Extensions.Options;

namespace Bayubai.Identity.Tests;

public class SmtpEmailSenderTests
{
    [Theory]
    [InlineData("550")]
    [InlineData("530")]
    public async Task Refused_recipient_is_not_named_in_the_exception(string code)
    {
        const string Recipient = "parent@example.test";
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = RefuseRecipientsAsync(listener, code);
        var sender = new SmtpEmailSender(Options.Create(new EmailOptions { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port }));

        var error = await Should.ThrowAsync<EmailNotSentException>(() =>
            sender.SendAsync(new EmailMessage(Recipient, "Subject", "Body"), CancellationToken.None));

        error.Message.ShouldContain(code);
        error.ToString().ShouldNotContain(Recipient);
        await server;
    }

    [Fact]
    public async Task Unreachable_server_means_the_message_was_not_sent()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var sender = new SmtpEmailSender(Options.Create(new EmailOptions { Host = "127.0.0.1", Port = port }));

        await Should.ThrowAsync<EmailNotSentException>(() =>
            sender.SendAsync(new EmailMessage("parent@example.test", "Subject", "Body"), CancellationToken.None));
    }

    [Fact]
    public async Task Connection_lost_after_the_message_is_not_reported_as_unsent()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = TakeMessageAndHangUpAsync(listener);
        var sender = new SmtpEmailSender(Options.Create(new EmailOptions { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port }));

        var error = await Should.ThrowAsync<Exception>(() =>
            sender.SendAsync(new EmailMessage("parent@example.test", "Subject", "Body"), CancellationToken.None));

        error.ShouldNotBeOfType<EmailNotSentException>();
        (await server).ShouldBeTrue();
    }

    [Fact]
    public async Task Connection_lost_after_the_recipient_does_not_name_them_in_the_exception()
    {
        const string Recipient = "parent@example.test";
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = HangUpOnDataAsync(listener);
        var sender = new SmtpEmailSender(Options.Create(new EmailOptions { Host = "127.0.0.1", Port = ((IPEndPoint)listener.LocalEndpoint).Port }));

        var error = await Should.ThrowAsync<Exception>(() =>
            sender.SendAsync(new EmailMessage(Recipient, "Subject", "Body"), CancellationToken.None));

        error.ShouldNotBeOfType<EmailNotSentException>();
        error.ToString().ShouldNotContain(Recipient);
        (await server).ShouldBeTrue();
    }

    // Quotes the accepted address, as real servers do; returns whether the client got as far as DATA.
    private static async Task<bool> HangUpOnDataAsync(TcpListener listener)
    {
        using var peer = await listener.AcceptTcpClientAsync();
        await using var stream = peer.GetStream();
        using var reader = new StreamReader(stream);
        await using var writer = new StreamWriter(stream) { NewLine = "\r\n", AutoFlush = true };
        await writer.WriteLineAsync("220 test");
        while (await reader.ReadLineAsync() is { } command)
        {
            if (command == "DATA")
            {
                return true;
            }

            await writer.WriteLineAsync(command.StartsWith("RCPT TO:", StringComparison.Ordinal)
                ? $"250 2.1.5 {command["RCPT TO:".Length..]} recipient ok"
                : "250 ok");
        }

        return false;
    }

    // Returns whether the whole message arrived before the connection was closed.
    private static async Task<bool> TakeMessageAndHangUpAsync(TcpListener listener)
    {
        using var peer = await listener.AcceptTcpClientAsync();
        await using var stream = peer.GetStream();
        using var reader = new StreamReader(stream);
        await using var writer = new StreamWriter(stream) { NewLine = "\r\n", AutoFlush = true };
        await writer.WriteLineAsync("220 test");
        while (await reader.ReadLineAsync() is { } line)
        {
            if (line == ".")
            {
                return true;
            }

            if (line == "DATA")
            {
                await writer.WriteLineAsync("354 go on");
            }
            else if (line.StartsWith("EHLO", StringComparison.Ordinal) || line.StartsWith("MAIL", StringComparison.Ordinal) || line.StartsWith("RCPT", StringComparison.Ordinal))
            {
                await writer.WriteLineAsync("250 ok");
            }
        }

        return false;
    }

    // Real servers quote the refused address in their reply.
    private static async Task RefuseRecipientsAsync(TcpListener listener, string code)
    {
        using var peer = await listener.AcceptTcpClientAsync();
        await using var stream = peer.GetStream();
        using var reader = new StreamReader(stream);
        await using var writer = new StreamWriter(stream) { NewLine = "\r\n", AutoFlush = true };
        await writer.WriteLineAsync("220 test");
        while (await reader.ReadLineAsync() is { } command)
        {
            await writer.WriteLineAsync(command.StartsWith("RCPT TO:", StringComparison.Ordinal)
                ? $"{code} 5.1.1 {command["RCPT TO:".Length..]} unknown user"
                : "250 ok");
        }
    }
}
