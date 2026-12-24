using System.Diagnostics;
using System.Net;
using System.Text.Json.Serialization;
using MailKit.Security;

namespace WebApi.Email;

internal sealed class SmtpOptions
{
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; }
    public SecureSocketOptions Security { get; init; } = SecureSocketOptions.StartTls;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);
    public string? Username { get; init; }

    [JsonIgnore, DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public string? Password { get; init; }

    public bool IsValid(bool development)
    {
        if (Uri.CheckHostName(Host) == UriHostNameType.Unknown || Port is < 1 or > 65535 ||
            Timeout < TimeSpan.FromSeconds(1) || Timeout > TimeSpan.FromSeconds(30))
        {
            return false;
        }

        var anonymous = string.IsNullOrEmpty(Username) && string.IsNullOrEmpty(Password);
        if (Security == SecureSocketOptions.None)
        {
            return development && anonymous && IsLocalServer();
        }

        return Security is SecureSocketOptions.StartTls or SecureSocketOptions.SslOnConnect &&
            (anonymous || (!string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(Password)));
    }

    private bool IsLocalServer() =>
        Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        Host.Equals("mailpit", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(Host, out var address) && IPAddress.IsLoopback(address));
}
