using System.Net.Mail;

namespace ConexyAI.Service.Payments;

internal static class NpdReceiptContact
{
    internal static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 254) return null;
        var address = raw.Trim();
        if (address.Any(c => c <= ' ' || c >= 127) ||
            !MailAddress.TryCreate(address, out var mailbox) || mailbox.Address != address ||
            mailbox.DisplayName != "" || !mailbox.Host.Contains('.') ||
            mailbox.Host.Equals("users.noreply.github.com", StringComparison.OrdinalIgnoreCase) ||
            mailbox.Host.Equals("noreply.github.com", StringComparison.OrdinalIgnoreCase))
            return null;
        return address;
    }
}

public sealed class ReceiptEmailInvalidException : Exception;
