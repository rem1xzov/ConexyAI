using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Text;
using ConexyAI.Configuration;
using Microsoft.Extensions.Options;

namespace ConexyAI.Service.Payments;

public enum ReceiptMailOutcome { AcceptedBySmtp, RejectedBeforeAcceptance, Unknown }

public record NpdReceiptMail(Guid PaymentId, string Recipient, string OfficialUrl, string ServiceName, int AmountRub);

public interface INpdReceiptMailer
{
    Task<ReceiptMailOutcome> SendAsync(NpdReceiptMail receipt, CancellationToken ct);
}

/// <summary>Same SMTP configuration as account messages, with deliberately separate delivery semantics.</summary>
public sealed class NpdReceiptMailer(IOptions<SmtpOptions> options) : INpdReceiptMailer
{
    public async Task<ReceiptMailOutcome> SendAsync(NpdReceiptMail receipt, CancellationToken ct)
    {
        var smtp = options.Value;
        // Never send this link/recipient over a configuration that opts out of STARTTLS.
        var from = string.IsNullOrWhiteSpace(smtp.FromEmail) ? smtp.User : smtp.FromEmail;
        if (!smtp.IsConfigured || !smtp.EnableSsl || smtp.Port is <= 0 or > 65535 ||
            !MailAddress.TryCreate(from, smtp.FromName, Encoding.UTF8, out var sender) ||
            !MailAddress.TryCreate(receipt.Recipient, out var recipient))
            return ReceiptMailOutcome.RejectedBeforeAcceptance;

        var amount = receipt.AmountRub.ToString("N0", CultureInfo.GetCultureInfo("ru-RU"));
        using var message = new MailMessage(sender, recipient)
        {
            Subject = "Чек за оплату ConexyAI",
            SubjectEncoding = Encoding.UTF8,
            BodyEncoding = Encoding.UTF8,
            Body = $"""
                Здравствуйте! Чек из приложения «Мой налог» за оплату ConexyAI:

                {receipt.ServiceName}
                Сумма: {amount} ₽
                Открыть чек: {receipt.OfficialUrl}

                Номер заказа ConexyAI: {receipt.PaymentId:D}
                """,
        };
        using var client = new SmtpClient(smtp.Host, smtp.Port)
        {
            EnableSsl = true,
            UseDefaultCredentials = false,
            Credentials = new NetworkCredential(smtp.User, smtp.Password),
            DeliveryMethod = SmtpDeliveryMethod.Network,
        };
        try
        {
            await client.SendMailAsync(message, ct);
            return ReceiptMailOutcome.AcceptedBySmtp;
        }
        catch (SmtpFailedRecipientException)
        {
            // There is exactly one recipient, so an explicit RCPT rejection means no delivery.
            return ReceiptMailOutcome.RejectedBeforeAcceptance;
        }
        catch (SmtpException ex) when ((int)ex.StatusCode is >= 400 and <= 599)
        {
            // Explicit negative SMTP reply instead of a network disconnect with no SMTP status.
            return ReceiptMailOutcome.RejectedBeforeAcceptance;
        }
        catch (Exception ex) when (ex is SmtpException or IOException or OperationCanceledException)
        {
            // The server might have accepted DATA just before the connection broke. No blind resend.
            return ReceiptMailOutcome.Unknown;
        }
    }
}
