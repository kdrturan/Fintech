using System.Globalization;
using Banking.SharedKernel;

namespace Banking.Modules.Notifications.Domain;

/// <summary>
/// A message to one user about something that happened to them, worded for them, in Turkish. It says no more than the
/// user needs (KVKK): an account appears only as its last four characters, and nobody else is named. It is stored first
/// and sent afterwards, from the stored row, so the list the user reads is what they were told.
/// </summary>
public sealed class Notification
{
    public const int MaxDeliveryErrorLength = 200;

    // Turkish style, whatever the server's culture: 1.250,50. Built by hand so that it does not depend on the ICU data of
    // the machine (a container may have none).
    private static readonly NumberFormatInfo TurkishNumbers = new() { NumberDecimalSeparator = ",", NumberGroupSeparator = "." };

    private Notification(Guid id, Guid userId, NotificationKind kind, string text, Guid messageId)
    {
        Id = id;
        UserId = userId;
        Kind = kind;
        Text = text;
        MessageId = messageId;
    }

    public Guid Id { get; }

    /// <summary>Who it is for. Only they can read it.</summary>
    public Guid UserId { get; }

    public NotificationKind Kind { get; }

    public string Text { get; }

    /// <summary>The event it was made from, so that a notification can be traced back to what caused it.</summary>
    public Guid MessageId { get; }

    /// <summary>
    /// The subject line of its e-mail. No amount and no account: a phone shows subjects on its locked screen.
    /// </summary>
    public string Subject => Kind switch
    {
        NotificationKind.MoneyIn => "Hesabınıza para geldi",
        NotificationKind.MoneyOut => "Hesabınızdan para çıktı",
        NotificationKind.TransferFailed => "Transferiniz gerçekleşmedi",
        NotificationKind.SessionRevoked => "Güvenlik uyarısı: bir oturumunuz kapatıldı",
        _ => "Bildiriminiz var",
    };

    /// <summary>When the mail server took it; null while it waits. Taken by the server, not necessarily read by the user.</summary>
    public DateTimeOffset? DeliveredAt { get; private set; }

    /// <summary>How often sending this notification failed. An unreachable mail server is not counted: that is not its fault.</summary>
    public int DeliveryAttempts { get; private set; }

    /// <summary>Why it failed the last time, as a short code. Never the server's own words: those often repeat the address.</summary>
    public string? DeliveryError { get; private set; }

    /// <summary>After a failure it is left alone until then, longer after every failure.</summary>
    public DateTimeOffset? NextDeliveryAt { get; private set; }

    /// <summary>Set once it has failed too often: it is not sent any more until a person gives it back (Banking.Ops).</summary>
    public DateTimeOffset? DeliverySetAsideAt { get; private set; }

    public static Notification MoneyIn(Guid messageId, Guid userId, Guid accountId, decimal amount, string currency) =>
        Create(messageId, userId, NotificationKind.MoneyIn, $"{Mask(accountId)} ile biten hesabınıza {Format(amount, currency)} geldi.");

    public static Notification MoneyOut(Guid messageId, Guid userId, Guid accountId, decimal amount, string currency) =>
        Create(messageId, userId, NotificationKind.MoneyOut, $"{Mask(accountId)} ile biten hesabınızdan {Format(amount, currency)} çıktı.");

    /// <param name="messageId">The event it is made from.</param>
    /// <param name="userId">The user who asked for the transfer.</param>
    /// <param name="amount">The amount that did not move.</param>
    /// <param name="currency">ISO 4217 code.</param>
    /// <param name="reason">The Ledger's error code, such as <c>ledger.insufficient_funds</c>.</param>
    public static Notification TransferFailed(Guid messageId, Guid userId, decimal amount, string currency, string reason) =>
        Create(messageId, userId, NotificationKind.TransferFailed, $"{Format(amount, currency)} tutarındaki transferiniz gerçekleşmedi: {Explain(reason)}.");

    public static Notification SessionRevoked(Guid messageId, Guid userId) =>
        Create(messageId, userId, NotificationKind.SessionRevoked, "Güvenlik nedeniyle bir oturumunuz kapatıldı. O cihazda yeniden giriş yapmanız gerekecek.");

    /// <summary>The mail server has taken it. The first time stands.</summary>
    public void MarkDelivered(DateTimeOffset at) => DeliveredAt ??= at;

    /// <summary>
    /// Sending it failed once more. The next attempt waits <paramref name="retryDelay"/>, doubled after every further
    /// failure. Returns true if this was the last attempt allowed and the notification is now set aside.
    /// </summary>
    public bool DeliveryFailed(string error, DateTimeOffset at, int maxAttempts, TimeSpan retryDelay)
    {
        ArgumentNullException.ThrowIfNull(error);

        DeliveryAttempts++;
        DeliveryError = error.Length <= MaxDeliveryErrorLength ? error : error[..MaxDeliveryErrorLength];
        if (DeliveryAttempts < maxAttempts)
        {
            NextDeliveryAt = at + retryDelay * Math.Pow(2, DeliveryAttempts - 1);
            return false;
        }

        NextDeliveryAt = null;
        DeliverySetAsideAt = at;
        return true;
    }

    /// <summary>The last four characters of the account's id: enough for the customer to recognise it, too little for anyone else.</summary>
    public static string Mask(Guid accountId) => accountId.ToString("N")[^4..];

    /// <summary>The amount with as many decimals as the currency has: <c>1.250,50 TRY</c>, <c>1.500 JPY</c>.</summary>
    public static string Format(decimal amount, string currency)
    {
        var decimals = Currency.TryFromCode(currency, out var known) ? known.MinorUnits : 2;
        return $"{amount.ToString($"N{decimals}", TurkishNumbers)} {currency}";
    }

    private static Notification Create(Guid messageId, Guid userId, NotificationKind kind, string text)
    {
        if (userId == Guid.Empty)
        {
            throw new ArgumentException("A notification needs the user it is for.", nameof(userId));
        }

        return new Notification(Guid.CreateVersion7(), userId, kind, text, messageId);
    }

    /// <summary>The customer's words for the Ledger's codes. A code this module does not know gets a general answer.</summary>
    private static string Explain(string reason) => reason switch
    {
        "ledger.insufficient_funds" => "bakiyeniz yetersiz",
        "ledger.account_not_found" => "hesap bulunamadı",
        "ledger.currency_mismatch" => "hesapların para birimleri farklı",
        _ => "işlem reddedildi",
    };
}
