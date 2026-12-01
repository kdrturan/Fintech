using System.Globalization;
using System.Text.RegularExpressions;
using Serilog.Core;
using Serilog.Events;

namespace Banking.Web.Logging;

/// <summary>
/// The last step before a log event reaches any sink: personal data and secrets are masked here, whoever logged them
/// (our code, the framework or a library). Our own messages are written not to carry them; this is the rule that holds
/// when one slips through (KVKK).
/// <list type="bullet">
/// <item>An e-mail address anywhere in a value keeps its first character and its domain: <c>a***@example.com</c>.</item>
/// <item>A property whose name says it holds a secret (a password, a token, a key) loses its whole value.</item>
/// </list>
/// Destructured objects (<c>{@Request}</c>) are walked member by member. What it cannot reach: the exception's own
/// message and stack trace, and text written into the message template itself instead of a property.
/// </summary>
public sealed partial class SensitiveDataMasking : ILogEventEnricher
{
    public const string Redacted = "***";

    private static readonly string[] SecretNames = ["password", "secret", "token", "authorization", "apikey", "cookie"];

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        ArgumentNullException.ThrowIfNull(logEvent);

        foreach (var (name, value) in logEvent.Properties.ToList())
        {
            var masked = Mask(name, value);
            if (!ReferenceEquals(masked, value))
            {
                logEvent.AddOrUpdateProperty(new LogEventProperty(name, masked));
            }
        }
    }

    /// <summary>The value to write in place of <paramref name="value"/>; the same instance when nothing needs masking.</summary>
    internal static LogEventPropertyValue Mask(string name, LogEventPropertyValue value)
    {
        if (IsSecret(name))
        {
            return new ScalarValue(Redacted);
        }

        return value switch
        {
            ScalarValue scalar => MaskScalar(scalar),
            StructureValue structure => MaskStructure(structure),
            SequenceValue sequence => MaskSequence(sequence),
            DictionaryValue dictionary => MaskDictionary(dictionary),
            _ => value,
        };
    }

    /// <summary>Masks every e-mail address in <paramref name="text"/>.</summary>
    public static string MaskEmails(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Contains('@', StringComparison.Ordinal)
            ? Email().Replace(text, match => string.Concat(match.Groups["first"].Value, Redacted, "@", match.Groups["domain"].Value))
            : text;
    }

    private static bool IsSecret(string name)
    {
        // A separator does not change what a name means: api_key and X-Api-Key are as much an API key as ApiKey is.
        var bare = name.Replace("_", string.Empty, StringComparison.Ordinal).Replace("-", string.Empty, StringComparison.Ordinal);
        return SecretNames.Any(secret => bare.Contains(secret, StringComparison.OrdinalIgnoreCase));
    }

    private static ScalarValue MaskScalar(ScalarValue scalar)
    {
        var text = scalar.Value switch
        {
            null or bool or char or Enum or Guid or DateTime or DateTimeOffset or TimeSpan or DateOnly or TimeOnly => null,
            string value => value,
            // A number has no e-mail address in it; anything else is written with its ToString, so that is what is checked.
            IFormattable formattable when IsNumber(formattable) => null,
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            var other => other.ToString(),
        };

        if (text is null)
        {
            return scalar;
        }

        var masked = MaskEmails(text);
        return masked == text ? scalar : new ScalarValue(masked);
    }

    private static bool IsNumber(IFormattable value) =>
        value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal or Int128 or UInt128 or Half;

    private static StructureValue MaskStructure(StructureValue structure)
    {
        var properties = structure.Properties.Select(property => (property, masked: Mask(property.Name, property.Value))).ToList();
        return properties.TrueForAll(pair => ReferenceEquals(pair.property.Value, pair.masked))
            ? structure
            : new StructureValue(properties.Select(pair => new LogEventProperty(pair.property.Name, pair.masked)), structure.TypeTag);
    }

    private static SequenceValue MaskSequence(SequenceValue sequence)
    {
        var elements = sequence.Elements.Select(element => (element, masked: Mask(string.Empty, element))).ToList();
        return elements.TrueForAll(pair => ReferenceEquals(pair.element, pair.masked))
            ? sequence
            : new SequenceValue(elements.Select(pair => pair.masked));
    }

    private static DictionaryValue MaskDictionary(DictionaryValue dictionary)
    {
        var entries = dictionary.Elements
            .Select(entry => (entry, masked: Mask(entry.Key.Value?.ToString() ?? string.Empty, entry.Value)))
            .ToList();
        return entries.TrueForAll(pair => ReferenceEquals(pair.entry.Value, pair.masked))
            ? dictionary
            : new DictionaryValue(entries.Select(pair => new KeyValuePair<ScalarValue, LogEventPropertyValue>(pair.entry.Key, pair.masked)));
    }

    // Non-backtracking: the time it takes grows with the length of the text only, whatever the text is. A timeout would
    // throw inside the enricher, and Serilog would then write the event without the masking.
    [GeneratedRegex(
        @"(?<first>[A-Za-z0-9])[A-Za-z0-9._%+-]*@(?<domain>[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,})",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex Email();
}
