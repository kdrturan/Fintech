using MimeKit;

namespace Banking.Modules.Notifications.Infrastructure.Delivery;

/// <summary>How the connection to the mail server is protected.</summary>
public enum SmtpSecurity
{
    /// <summary>Starts in plain text and must switch to TLS before anything is sent (port 587). Without TLS nothing is sent.</summary>
    StartTls,

    /// <summary>TLS from the first byte (port 465).</summary>
    TlsOnConnect,

    /// <summary>No encryption: for Mailpit on this machine, never across a network.</summary>
    None,
}

/// <summary>The mail server notifications are handed to. Checked when the application starts.</summary>
public sealed class SmtpOptions
{
    public const string SectionName = "Smtp";

    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 587;

    /// <summary>Encrypted unless said otherwise: the texts carry amounts, and the address says who the customer is.</summary>
    public SmtpSecurity Security { get; set; } = SmtpSecurity.StartTls;

    /// <summary>Empty when the server asks for no sign-in.</summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>Never in the repository: user-secrets in development, a secret store in production.</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>Who the e-mails are from, such as <c>Banking &lt;no-reply@bank.example&gt;</c>.</summary>
    public string From { get; set; } = string.Empty;

    /// <summary>
    /// How long one step may take: connecting and signing in, or handing over one e-mail. The notification's row is
    /// locked meanwhile, so a server that stopped answering must not hold it for long.
    /// </summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    internal bool HasUsableFrom() => MailboxAddress.TryParse(From, out var from) && !string.IsNullOrEmpty(from.Domain);
}
