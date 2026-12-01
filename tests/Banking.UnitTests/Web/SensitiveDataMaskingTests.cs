using System.Globalization;
using Banking.Web.Logging;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;

namespace Banking.UnitTests.Web;

/// <summary>What the masking does to an event before any sink sees it (5.2, KVKK).</summary>
public sealed class SensitiveDataMaskingTests
{
    [Fact]
    public void An_email_address_keeps_its_first_character_and_its_domain()
    {
        var logged = Log("Sign-in for {Email}", "ahmet.yilmaz@example.com");

        logged.Properties["Email"].ShouldBe(Scalar("a***@example.com"));
        logged.RenderMessage(CultureInfo.InvariantCulture).ShouldBe("Sign-in for \"a***@example.com\"");
    }

    [Fact]
    public void Every_address_inside_a_text_is_masked_and_the_rest_of_the_text_kept()
    {
        var logged = Log("{Note}", "From ahmet@example.com to ayse_k@bank.com.tr, twice.");

        logged.Properties["Note"].ShouldBe(Scalar("From a***@example.com to a***@bank.com.tr, twice."));
    }

    [Theory]
    [InlineData("teller")]
    [InlineData("50 @ 3%")]
    [InlineData("someone@localhost")]
    [InlineData("@example.com")]
    public void Text_without_an_address_is_left_as_it_is(string text)
    {
        Log("{Note}", text).Properties["Note"].ShouldBe(Scalar(text));
    }

    [Theory]
    [InlineData("Password")]
    [InlineData("NewPassword")]
    [InlineData("AccessToken")]
    [InlineData("refreshToken")]
    [InlineData("Authorization")]
    [InlineData("ApiKey")]
    [InlineData("ClientSecret")]
    [InlineData("Cookie")]
    [InlineData("api_key")]
    [InlineData("access_token")]
    public void A_property_named_after_a_secret_loses_its_whole_value(string name)
    {
        var logged = Log($"{{{name}}} and {{Count}}", "Correct-Horse-9", 3);

        logged.Properties[name].ShouldBe(Scalar(SensitiveDataMasking.Redacted));
        logged.Properties["Count"].ShouldBe(Scalar(3));
    }

    [Fact]
    public void A_secret_is_removed_whatever_its_type()
    {
        Log("{Token}", 123456).Properties["Token"].ShouldBe(Scalar(SensitiveDataMasking.Redacted));
    }

    [Fact]
    public void A_destructured_object_is_masked_member_by_member()
    {
        var logged = Log("{@Request}", new { Email = "ahmet@example.com", Password = "Correct-Horse-9", Amount = 10m });

        var request = logged.Properties["Request"].ShouldBeOfType<StructureValue>();
        Member(request, "Email").ShouldBe(Scalar("a***@example.com"));
        Member(request, "Password").ShouldBe(Scalar(SensitiveDataMasking.Redacted));
        Member(request, "Amount").ShouldBe(Scalar(10m));
    }

    [Fact]
    public void Objects_inside_objects_are_masked_too()
    {
        var logged = Log("{@Command}", new { User = new { Email = "ahmet@example.com", Session = new { RefreshToken = "abc" } } });

        var user = Member(logged.Properties["Command"].ShouldBeOfType<StructureValue>(), "User").ShouldBeOfType<StructureValue>();
        Member(user, "Email").ShouldBe(Scalar("a***@example.com"));
        Member(Member(user, "Session").ShouldBeOfType<StructureValue>(), "RefreshToken").ShouldBe(Scalar(SensitiveDataMasking.Redacted));
    }

    [Fact]
    public void Every_element_of_a_list_is_masked()
    {
        var logged = Log("{Recipients}", new List<string> { "ahmet@example.com", "teller" });

        var recipients = logged.Properties["Recipients"].ShouldBeOfType<SequenceValue>();
        recipients.Elements.ShouldBe(new LogEventPropertyValue[] { Scalar("a***@example.com"), Scalar("teller") });
    }

    [Fact]
    public void A_dictionary_is_masked_by_key_and_by_value()
    {
        var logged = Log("{Headers}", new Dictionary<string, string> { ["Authorization"] = "Bearer eyJ", ["From"] = "ahmet@example.com" });

        var headers = logged.Properties["Headers"].ShouldBeOfType<DictionaryValue>();
        headers.Elements[new ScalarValue("Authorization")].ShouldBe(Scalar(SensitiveDataMasking.Redacted));
        headers.Elements[new ScalarValue("From")].ShouldBe(Scalar("a***@example.com"));
    }

    [Fact]
    public void A_name_written_with_separators_is_still_recognised()
    {
        // Header names have dashes, which a template property cannot; they come in as dictionary keys.
        var logged = Log("{Headers}", new Dictionary<string, string> { ["X-Api-Key"] = "k-123", ["X-Request-Id"] = "r-456" });

        var headers = logged.Properties["Headers"].ShouldBeOfType<DictionaryValue>();
        headers.Elements[new ScalarValue("X-Api-Key")].ShouldBe(Scalar(SensitiveDataMasking.Redacted));
        headers.Elements[new ScalarValue("X-Request-Id")].ShouldBe(Scalar("r-456"));
    }

    [Fact]
    public void An_object_logged_without_destructuring_is_masked_in_the_text_it_is_written_as()
    {
        // Without @ Serilog writes the object's ToString(), and a record's ToString() prints every member.
        var logged = Log("{Contact}", new Contact("ahmet@example.com"));

        logged.Properties["Contact"].ShouldBe(Scalar("Contact { Email = a***@example.com }"));
    }

    [Fact]
    public void An_object_an_enricher_put_into_the_event_is_checked_as_the_text_it_would_be_written_as()
    {
        // Serilog itself turns such an object into text when the event is made; an enricher can add one as it is.
        var logged = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Information, null, new MessageTemplateParser().Parse("{Contact}"), []);
        logged.AddOrUpdateProperty(new LogEventProperty("Contact", new ScalarValue(new Contact("ahmet@example.com"))));

        new SensitiveDataMasking().Enrich(logged, null!);

        logged.Properties["Contact"].ShouldBe(Scalar("Contact { Email = a***@example.com }"));
    }

    [Fact]
    public void Numbers_ids_dates_and_enums_are_kept_as_they_are()
    {
        var id = Guid.CreateVersion7();
        var at = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.FromHours(3));

        var logged = Log("{Amount} {Id} {At} {Level}", 12.50m, id, at, LogEventLevel.Warning);

        logged.Properties["Amount"].ShouldBe(Scalar(12.50m));
        logged.Properties["Id"].ShouldBe(Scalar(id));
        logged.Properties["At"].ShouldBe(Scalar(at));
        logged.Properties["Level"].ShouldBe(Scalar(LogEventLevel.Warning));
    }

    [Fact]
    public void Text_written_into_the_template_itself_is_out_of_its_reach()
    {
        // The known limit, and the reason CA2254 is an error: a template is a constant, values go into properties.
        var logged = Log("Sign-in for ahmet@example.com");

        logged.RenderMessage(CultureInfo.InvariantCulture).ShouldBe("Sign-in for ahmet@example.com");
    }

    private static LogEvent Log(string template, params object?[] values)
    {
        var sink = new LastEvent();
        using var logger = new LoggerConfiguration().Enrich.With<SensitiveDataMasking>().WriteTo.Sink(sink).CreateLogger();
        logger.Information(template, values);
        return sink.Event.ShouldNotBeNull();
    }

    private static ScalarValue Scalar(object? value) => new(value);

    private static LogEventPropertyValue Member(StructureValue structure, string name) =>
        structure.Properties.Single(property => property.Name == name).Value;

    private sealed record Contact(string Email);

    private sealed class LastEvent : ILogEventSink
    {
        public LogEvent? Event { get; private set; }

        public void Emit(LogEvent logEvent) => Event = logEvent;
    }
}
