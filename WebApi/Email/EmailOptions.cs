using MimeKit;

namespace WebApi.Email;

internal sealed class EmailOptions
{
    public string FromName { get; init; } = string.Empty;
    public string FromAddress { get; init; } = string.Empty;
    public string ConfirmationUrl { get; init; } = string.Empty;

    public bool IsValid(bool development)
    {
        if (string.IsNullOrWhiteSpace(FromName) || FromName.Any(char.IsControl) ||
            !IsSingleMailbox(FromAddress))
        {
            return false;
        }

        return Uri.TryCreate(ConfirmationUrl, UriKind.Absolute, out var url)
            && url.IsWellFormedOriginalString()
            && url.Host.Length > 0
            && url.UserInfo.Length == 0
            && url.Query.Length == 0
            && url.Fragment.Length == 0
            && (url.Scheme == Uri.UriSchemeHttps ||
                (development && url.IsLoopback && url.Scheme == Uri.UriSchemeHttp));
    }

    public static bool IsSingleMailbox(string address) =>
        !string.IsNullOrWhiteSpace(address) &&
        !address.Any(char.IsControl) &&
        MailboxAddress.TryParse(address, out var mailbox) &&
        mailbox.Address == address && mailbox.Domain.Length > 0;
}
