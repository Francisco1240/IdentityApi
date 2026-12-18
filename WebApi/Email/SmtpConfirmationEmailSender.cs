using System.Text.Encodings.Web;
using Application.Abstractions.Email;
using Domain.Shared;
using MailKit;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Options;
using MimeKit;

namespace WebApi.Email;

internal sealed class SmtpConfirmationEmailSender(
    IOptions<EmailOptions> emailOptions,
    IOptions<SmtpOptions> smtpOptions,
    ILogger<SmtpConfirmationEmailSender> logger) : IConfirmationEmailSender
{
    public async Task<Result> SendAsync(
        string recipient,
        Guid userId,
        string code,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (userId == Guid.Empty || code is not { Length: > 0 and <= 4096 } ||
            !code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            !EmailOptions.IsSingleMailbox(recipient))
        {
            return Result.Failure(ConfirmationEmailErrors.DeliveryFailed);
        }

        var smtp = smtpOptions.Value;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(smtp.Timeout);
        var accepted = false;

        try
        {
            using var message = CreateMessage(recipient, userId, code);
            using var client = new SmtpClient { Timeout = (int)smtp.Timeout.TotalMilliseconds };
            await client.ConnectAsync(smtp.Host, smtp.Port, smtp.Security, budget.Token);

            var format = FormatOptions.Default.Clone();
            format.International = message.From.Mailboxes.Single().IsInternational ||
                                   message.To.Mailboxes.Single().IsInternational;
            if (format.International && !client.Capabilities.Contains(SmtpCapability.UTF8))
            {
                return DeliveryFailure("SmtpUtf8Unavailable");
            }

            if (!string.IsNullOrEmpty(smtp.Username))
            {
                await client.AuthenticateAsync(smtp.Username, smtp.Password!, budget.Token);
            }

            await client.SendAsync(format, message, budget.Token);
            accepted = true;
            await client.DisconnectAsync(true, budget.Token);
            return Result.Success();
        }
        catch (Exception) when (accepted)
        {
            // The server already accepted DATA. A failed QUIT must not trigger a duplicate.
            logger.LogWarning("SMTP disconnect failed after message acceptance.");
            return Result.Success();
        }
        catch (Exception exception)
        {
            // SMTP replies and exceptions can contain credentials, recipients or message data.
            cancellationToken.ThrowIfCancellationRequested();
            return DeliveryFailure(budget.IsCancellationRequested ? "Timeout" : exception switch
            {
                SmtpCommandException => "Rejected",
                MailKit.Security.AuthenticationException => "Authentication",
                MailKit.Security.SslHandshakeException => "Tls",
                _ => "Transport"
            });
        }
    }

    private Result DeliveryFailure(string category)
    {
        logger.LogWarning("Confirmation email delivery failed ({Category}).", category);
        return Result.Failure(ConfirmationEmailErrors.DeliveryFailed);
    }

    private MimeMessage CreateMessage(string recipient, Guid userId, string code)
    {
        var email = emailOptions.Value;
        var url = new UriBuilder(email.ConfirmationUrl)
        {
            Fragment = $"userId={userId:D}&code={Uri.EscapeDataString(code)}"
        }.Uri.AbsoluteUri;

        const string intro = "Hemos recibido una solicitud para crear una cuenta en IdentityApi.";
        const string notice = "El enlace dura hasta 24 horas y solo sirve antes de que venza el registro. Si no solicitaste esta cuenta, ignora este mensaje.";
        var body = new BodyBuilder
        {
            TextBody = $"{intro}\n\nActiva tu cuenta y establece tu contraseña en {url}\n\n{notice}",
            HtmlBody = $"""
                <p>{intro}</p>
                <p><a href="{HtmlEncoder.Default.Encode(url)}">Activar cuenta y establecer contraseña</a></p>
                <p>{notice}</p>
                """
        };

        var message = new MimeMessage
        {
            Subject = "Activa tu cuenta de IdentityApi",
            Body = body.ToMessageBody()
        };
        message.From.Add(new MailboxAddress(email.FromName, email.FromAddress));
        message.To.Add(MailboxAddress.Parse(recipient));
        return message;
    }
}
