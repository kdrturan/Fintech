using Banking.Modules.Notifications.Application.Abstractions;
using Banking.Modules.Notifications.Domain;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Banking.Modules.Notifications.Infrastructure.Delivery;

/// <summary>
/// Sends notifications as plain text e-mails. One per scope, so per round of the delivery: it connects when the first
/// e-mail goes out and keeps the connection for the rest of the round.
/// </summary>
/// <remarks>
/// What counts against a notification, and what does not:
/// <list type="bullet">
/// <item>Connecting or signing in fails, the server refuses the sender, or says it is closing (421): it would be so for
/// every notification. <see cref="DeliveryUnavailableException"/>.</item>
/// <item>The server refuses the recipient or the text: <see cref="DeliveryRefusedException"/>.</item>
/// <item>The connection breaks, or the server stops answering, in the middle of one e-mail: thrown as it is, and counted
/// against that one. It may be what breaks the connection, and uncounted it would be first in line forever. If the
/// server is really gone, connecting for the next one says so: an outage costs one attempt, not one per notification.</item>
/// </list>
/// </remarks>
internal sealed class SmtpNotificationSender(IOptions<SmtpOptions> options, TimeProvider time) : INotificationSender, IAsyncDisposable
{
    private readonly SmtpClient _client = new();

    private SmtpOptions Settings => options.Value;

    public async Task SendAsync(Notification notification, string address, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(notification);

        using var email = Compose(notification, address);
        await ConnectAsync(cancellationToken);

        try
        {
            await InTimeAsync(token => _client.SendAsync(new SmtpSendRequest(email), token), cancellationToken);
        }
        catch (SmtpCommandException refused)
        {
            // Only the codes: the server's text often repeats the address.
            var reason = $"{refused.ErrorCode} {(int)refused.StatusCode}";
            if (refused.ErrorCode == SmtpErrorCode.SenderNotAccepted || refused.StatusCode == SmtpStatusCode.ServiceNotAvailable)
            {
                throw new DeliveryUnavailableException($"The mail server takes no e-mail from the bank at the moment: {reason}.");
            }

            throw new DeliveryRefusedException(reason);
        }

        // After anything else (a timeout, a broken connection) MailKit has already hung up, so the next e-mail starts a
        // new conversation instead of reading the answer to this one.
    }

    public async ValueTask DisposeAsync()
    {
        await HangUpAsync(politely: true);
        _client.Dispose();
    }

    private async Task ConnectAsync(CancellationToken cancellationToken)
    {
        if (_client.IsConnected)
        {
            return;
        }

        try
        {
            await InTimeAsync(
                async token =>
                {
                    await _client.ConnectAsync(Settings.Host, Settings.Port, Protection(Settings.Security), token);
                    if (!string.IsNullOrEmpty(Settings.UserName))
                    {
                        await _client.AuthenticateAsync(Settings.UserName, Settings.Password, token);
                    }
                },
                cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Connected but not signed in is not a connection to send over.
            await HangUpAsync(politely: false);
            throw new DeliveryUnavailableException($"The mail server {Settings.Host}:{Settings.Port} cannot be used.", exception);
        }
    }

    private MimeMessage Compose(Notification notification, string address)
    {
        var from = MailboxAddress.Parse(Settings.From);
        var email = new MimeMessage
        {
            // The same id every time this notification is sent: if it goes out twice, a mailbox can tell.
            MessageId = $"{notification.Id:N}@{from.Domain}",
            Date = time.GetUtcNow(),
            Subject = notification.Subject,
            Body = new TextPart("plain") { Text = notification.Text },
        };
        email.From.Add(from);
        email.To.Add(MailboxAddress.Parse(address));

        // RFC 3834: no "I am on holiday" answers to this one.
        email.Headers.Add(HeaderId.AutoSubmitted, "auto-generated");
        return email;
    }

    /// <summary>A step that takes longer than <see cref="SmtpOptions.Timeout"/> fails with a <see cref="TimeoutException"/>.</summary>
    private async Task InTimeAsync(Func<CancellationToken, Task> step, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Settings.Timeout);
        try
        {
            await step(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The mail server did not answer within {Settings.Timeout}.");
        }
    }

    private async Task HangUpAsync(bool politely)
    {
        if (!_client.IsConnected)
        {
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _client.DisconnectAsync(politely, timeout.Token);
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or SmtpProtocolException or SmtpCommandException)
        {
            // The e-mails are already taken or already failed; a goodbye nobody answers changes neither.
        }
    }

    private static SecureSocketOptions Protection(SmtpSecurity security) => security switch
    {
        SmtpSecurity.None => SecureSocketOptions.None,
        SmtpSecurity.TlsOnConnect => SecureSocketOptions.SslOnConnect,

        // StartTls, not StartTlsWhenAvailable: someone in between could hide the offer and read everything.
        _ => SecureSocketOptions.StartTls,
    };
}
