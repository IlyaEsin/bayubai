using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Bayubai.Identity.Email;

internal sealed class SmtpEmailSender(IOptions<EmailOptions> options) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var mime = new MimeMessage();
        mime.From.Add(MailboxAddress.Parse(settings.From));
        mime.To.Add(MailboxAddress.Parse(message.To));
        mime.Subject = message.Subject;
        mime.Body = new TextPart("plain") { Text = message.TextBody };

        using var client = new SmtpClient();
        try
        {
            await client.ConnectAsync(settings.Host, settings.Port, settings.UseStartTls ? SecureSocketOptions.StartTls : SecureSocketOptions.None, cancellationToken);
            if (!string.IsNullOrEmpty(settings.UserName))
            {
                await client.AuthenticateAsync(settings.UserName, settings.Password ?? string.Empty, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new EmailNotSentException("The mail server could not be reached or refused the sign-in.", exception);
        }

        // The server's replies can quote the recipient's address, and unhandled exceptions are logged, so none of these passes the original on.
        try
        {
            await client.SendAsync(mime, cancellationToken);
        }
        catch (SmtpCommandException exception)
        {
            throw new EmailNotSentException($"The mail server refused the message: {exception.ErrorCode}, {(int)exception.StatusCode}.");
        }
        catch (ServiceNotAuthenticatedException)
        {
            throw new EmailNotSentException($"The mail server refused the message: {(int)SmtpStatusCode.AuthenticationRequired}.");
        }
        catch (SmtpProtocolException)
        {
            throw new IOException("The connection to the mail server broke while the message was being sent.");
        }

        await client.DisconnectAsync(quit: true, cancellationToken);
    }
}
