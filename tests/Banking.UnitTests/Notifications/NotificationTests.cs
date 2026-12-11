using Banking.Modules.Notifications.Domain;

namespace Banking.UnitTests.Notifications;

/// <summary>What the user reads: Turkish amounts, an account they can recognise, and nothing more than they need.</summary>
public sealed class NotificationTests
{
    private static readonly Guid Account = new("01937a2c-0000-7000-8000-00000000a1b2");

    private static readonly Guid User = Guid.CreateVersion7();

    [Theory]
    [InlineData(250, "TRY", "250,00 TRY")]
    [InlineData(1250.5, "TRY", "1.250,50 TRY")]
    [InlineData(1234567.89, "USD", "1.234.567,89 USD")]
    [InlineData(1500, "JPY", "1.500 JPY")]
    [InlineData(0.01, "EUR", "0,01 EUR")]
    public void Amounts_are_written_the_Turkish_way_with_the_currency_s_decimals(decimal amount, string currency, string expected)
    {
        Notification.Format(amount, currency).ShouldBe(expected);
    }

    [Fact]
    public void Money_in_names_the_account_by_its_last_four_characters_only()
    {
        var notification = Notification.MoneyIn(Guid.CreateVersion7(), User, Account, 250m, "TRY");

        notification.Text.ShouldBe("a1b2 ile biten hesabınıza 250,00 TRY geldi.");
        notification.Text.ShouldNotContain(Account.ToString("N")[..8]);
        notification.Kind.ShouldBe(NotificationKind.MoneyIn);
        notification.UserId.ShouldBe(User);
    }

    [Fact]
    public void Money_out_says_it_left_the_account()
    {
        Notification.MoneyOut(Guid.CreateVersion7(), User, Account, 30m, "TRY").Text
            .ShouldBe("a1b2 ile biten hesabınızdan 30,00 TRY çıktı.");
    }

    [Theory]
    [InlineData("ledger.insufficient_funds", "bakiyeniz yetersiz")]
    [InlineData("ledger.account_not_found", "hesap bulunamadı")]
    [InlineData("ledger.currency_mismatch", "hesapların para birimleri farklı")]
    [InlineData("ledger.something_new", "işlem reddedildi")]
    public void A_failed_transfer_says_why_in_the_customer_s_words(string reason, string explanation)
    {
        Notification.TransferFailed(Guid.CreateVersion7(), User, 30m, "TRY", reason).Text
            .ShouldBe($"30,00 TRY tutarındaki transferiniz gerçekleşmedi: {explanation}.");
    }

    [Fact]
    public void A_revoked_session_is_reported_without_details()
    {
        var notification = Notification.SessionRevoked(Guid.CreateVersion7(), User);

        notification.Kind.ShouldBe(NotificationKind.SessionRevoked);
        notification.Text.ShouldContain("Güvenlik nedeniyle");
    }

    [Fact]
    public void A_notification_remembers_the_event_it_was_made_from()
    {
        var messageId = Guid.CreateVersion7();

        Notification.MoneyIn(messageId, User, Account, 1m, "TRY").MessageId.ShouldBe(messageId);
    }

    [Fact]
    public void A_notification_needs_someone_to_tell()
    {
        Should.Throw<ArgumentException>(() => Notification.SessionRevoked(Guid.CreateVersion7(), Guid.Empty));
    }

    [Fact]
    public void Every_kind_has_a_subject_of_its_own_without_an_amount_or_an_account()
    {
        // A locked phone shows the subject to whoever looks at it.
        var subjects = new[]
        {
            Notification.MoneyIn(Guid.CreateVersion7(), User, Account, 250m, "TRY"),
            Notification.MoneyOut(Guid.CreateVersion7(), User, Account, 250m, "TRY"),
            Notification.TransferFailed(Guid.CreateVersion7(), User, 250m, "TRY", "ledger.insufficient_funds"),
            Notification.SessionRevoked(Guid.CreateVersion7(), User),
        }.Select(notification => notification.Subject).ToList();

        subjects.Distinct().Count().ShouldBe(Enum.GetValues<NotificationKind>().Length);
        subjects.ShouldAllBe(subject => !subject.Any(char.IsDigit) && !subject.Contains("a1b2"));
    }

    [Fact]
    public void Each_failed_delivery_doubles_the_wait_and_the_last_one_sets_it_aside()
    {
        var at = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var notification = Notification.SessionRevoked(Guid.CreateVersion7(), User);

        foreach (var minutes in new[] { 1, 2, 4, 8 })
        {
            notification.DeliveryFailed("RecipientNotAccepted 550", at, 5, TimeSpan.FromMinutes(1)).ShouldBeFalse();
            notification.NextDeliveryAt.ShouldBe(at.AddMinutes(minutes));
        }

        notification.DeliveryFailed("RecipientNotAccepted 550", at, 5, TimeSpan.FromMinutes(1)).ShouldBeTrue();
        notification.DeliveryAttempts.ShouldBe(5);
        notification.NextDeliveryAt.ShouldBeNull();
        notification.DeliverySetAsideAt.ShouldBe(at);
        notification.DeliveredAt.ShouldBeNull();
    }

    [Fact]
    public void A_long_delivery_error_is_cut_to_what_its_column_takes()
    {
        var notification = Notification.SessionRevoked(Guid.CreateVersion7(), User);

        notification.DeliveryFailed(new string('x', 5000), DateTimeOffset.UtcNow, 5, TimeSpan.FromMinutes(1));

        notification.DeliveryError!.Length.ShouldBe(Notification.MaxDeliveryErrorLength);
    }
}
