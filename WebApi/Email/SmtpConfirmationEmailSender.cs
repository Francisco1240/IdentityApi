using System.Text.Encodings.Web;
using Application.Abstractions.Email;
using Outcome = Application.Abstractions.Email.ConfirmationEmailDeliveryOutcome;
using MailKit;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Options;
using MimeKit;

namespace WebApi.Email;

internal sealed class SmtpConfirmationEmailSender(
    IOptions<EmailOptions> emailOptions,
    IOptions<SmtpOptions> smtpOptions,
    ILogger<SmtpConfirmationEmailSender> logger, IConfiguration config) : IConfirmationEmailSender
{
    public async Task<Outcome> SendAsync(
        string recipient,
        Guid userId,
        string code,
        CancellationToken cancellationToken, EmailPurpose purpose = EmailPurpose.Activation)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (userId == Guid.Empty || (purpose < EmailPurpose.PasswordChanged && code is not { Length: > 0 and <= 4096 }) ||
            !code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            !EmailOptions.IsSingleMailbox(recipient))
        {
            return Outcome.PermanentFailure;
        }

        var smtp = smtpOptions.Value;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(smtp.Timeout);
        var sending = false;
        var accepted = false;

        try
        {
            using var message = CreateMessage(recipient, userId, code, purpose);
            using var client = new SmtpClient { Timeout = (int)smtp.Timeout.TotalMilliseconds };
            await client.ConnectAsync(smtp.Host, smtp.Port, smtp.Security, budget.Token);

            var format = FormatOptions.Default.Clone();
            format.International = message.From.Mailboxes.Single().IsInternational ||
                                   message.To.Mailboxes.Single().IsInternational;
            if (format.International && !client.Capabilities.Contains(SmtpCapability.UTF8))
            {
                return DeliveryFailure(Outcome.PermanentFailure);
            }

            if (!string.IsNullOrEmpty(smtp.Username))
            {
                await client.AuthenticateAsync(smtp.Username, smtp.Password!, budget.Token);
            }

            budget.Token.ThrowIfCancellationRequested();
            sending = true;
            await client.SendAsync(format, message, budget.Token);
            accepted = true;
            await client.DisconnectAsync(true, budget.Token);
            return Outcome.Accepted;
        }
        catch (Exception) when (accepted)
        {
            // The server already accepted DATA. A failed QUIT must not trigger a duplicate.
            logger.LogWarning("SMTP disconnect failed after message acceptance.");
            return Outcome.Accepted;
        }
        catch (Exception exception)
        {
            // SMTP replies and exceptions can contain credentials, recipients or message data.
            if (!sending)
                cancellationToken.ThrowIfCancellationRequested();

            return DeliveryFailure(exception switch
            {
                SmtpCommandException e when (int)e.StatusCode is >= 400 and < 500 => Outcome.TransientFailure,
                SmtpCommandException e when (int)e.StatusCode is >= 500 and < 600 => Outcome.PermanentFailure,
                _ when sending => Outcome.DeliveryUnknown,
                MailKit.Security.AuthenticationException => Outcome.AuthenticationFailed,
                MailKit.Security.SslHandshakeException or NotSupportedException => Outcome.PermanentFailure,
                _ => Outcome.ConnectionFailed
            });
        }
    }

    private Outcome DeliveryFailure(Outcome category)
    {
        logger.LogWarning("Confirmation email delivery failed ({Category}).", category);
        return category;
    }

    private MimeMessage CreateMessage(string recipient, Guid userId, string code, EmailPurpose purpose)
    {
        var email = emailOptions.Value;
        var message = new MimeMessage();
        if (purpose == EmailPurpose.Activation)
        {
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
            message.Subject = "Activa tu cuenta de IdentityApi";
            message.Body = body.ToMessageBody();
        }
        else
        {
            var title = purpose switch
            {
                EmailPurpose.PasswordRecovery => "Restablecer contraseña",
                EmailPurpose.ConfirmEmailChange => "Confirmar correo nuevo",
                EmailPurpose.ApproveEmailChange => "Aprobar cambio de correo",
                EmailPurpose.PasswordChanged => "Contraseña actualizada",
                EmailPurpose.EmailChanged => "Correo actualizado",
                EmailPurpose.MfaChanged => "Cambio de seguridad de autenticación",
                EmailPurpose.AccountSuspended => "Cuenta suspendida",
                EmailPurpose.AccountReactivated => "Cuenta reactivada",
                EmailPurpose.SessionsRevoked => "Sesiones revocadas",
                EmailPurpose.EmailChangeRequested => "Solicitud de cambio de correo",
                _ => throw new InvalidOperationException("Unknown notification.")
            };
            message.Subject = "IdentityApi - " + title;
            var text = title + ". Si no reconoces la operación, contacta con soporte.";
            if (purpose < EmailPurpose.PasswordChanged)
            {
                var path = purpose == EmailPurpose.PasswordRecovery ? "reset-password" : "confirm-email-change";
                var form = new Uri(new Uri(config["OAuth:Issuer"]!), "/account/" + path);
                text += $"\n\nAbre {form} y pega este código privado (máximo 30 minutos). Nunca lo compartas.\n\n{code}";
            }
            message.Body = new TextPart("plain") { Text = text };
        }
        message.From.Add(new MailboxAddress(email.FromName, email.FromAddress));
        message.To.Add(MailboxAddress.Parse(recipient));
        return message;
    }
}
