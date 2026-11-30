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
}
