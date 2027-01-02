using System.Globalization;
using System.Text.Json;
using CoinOp.Contracts.Intake;

namespace CoinOp.Intake.Eval;

/// <summary>How one expected field is matched against what was read.</summary>
public enum MatchRule
{
    /// <summary>The same value, ignoring case, spacing and a trailing full stop.</summary>
    Equals,
    /// <summary>What was read contains the text (for long text such as renewal terms).</summary>
    Contains,
    /// <summary>Any one of several accepted values.</summary>
    AnyOf,
    /// <summary>Nothing may be read for this field (the document does not say, or a safety rule drops it).</summary>
    Absent,
}

/// <summary>One field the reader should get right.</summary>
public sealed record ExpectedField(string Name, MatchRule Rule, IReadOnlyList<string> Values);

/// <summary>
/// A sample's expected.json: the kind the classifier should name, the type it would be filed as in Inventory (the hint the
/// worker is given), and the fields to check. Fields not listed are not scored.
/// </summary>
public sealed record ExpectedDocument(string Kind, string? DeclaredType, IReadOnlyList<ExpectedField> Fields)
{
    public const string FileName = "expected.json";

    /// <summary>
    /// Reads expected.json. <c>fields</c> maps a field name to a string or number (equal), null (nothing read),
    /// <c>{ "contains": "..." }</c> or <c>{ "anyOf": ["...", "..."] }</c>. Throws <see cref="FormatException"/> with a plain
    /// reason when the file is not that shape.
    /// </summary>
    public static ExpectedDocument Parse(string json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException e)
        {
            throw new FormatException($"expected.json is not valid JSON: {e.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new FormatException("expected.json must be an object.");
            if (!root.TryGetProperty("kind", out var k) || k.ValueKind != JsonValueKind.String)
                throw new FormatException("expected.json needs \"kind\".");
            var kind = IntakeDocumentKinds.Classified.FirstOrDefault(c => string.Equals(c, k.GetString(), StringComparison.OrdinalIgnoreCase))
                ?? throw new FormatException($"\"kind\" must be one of: {string.Join(", ", IntakeDocumentKinds.Classified)}.");
            var declared = root.TryGetProperty("declaredType", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;

            var fields = new List<ExpectedField>();
            if (root.TryGetProperty("fields", out var f))
            {
                if (f.ValueKind != JsonValueKind.Object) throw new FormatException("\"fields\" must be an object.");
                foreach (var field in f.EnumerateObject()) fields.Add(Field(field.Name, field.Value));
            }
            return new ExpectedDocument(kind, declared, fields);
        }
    }

    private static ExpectedField Field(string name, JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => new ExpectedField(name, MatchRule.Absent, []),
        JsonValueKind.String => new ExpectedField(name, MatchRule.Equals, [value.GetString()!]),
        JsonValueKind.Number => new ExpectedField(name, MatchRule.Equals, [Number(name, value)]),
        JsonValueKind.Object when value.TryGetProperty("contains", out var c) && c.ValueKind == JsonValueKind.String =>
            new ExpectedField(name, MatchRule.Contains, [c.GetString()!]),
        JsonValueKind.Object when value.TryGetProperty("anyOf", out var a) && a.ValueKind == JsonValueKind.Array =>
            new ExpectedField(name, MatchRule.AnyOf, a.EnumerateArray().Select(v => v.ValueKind switch
            {
                JsonValueKind.String => v.GetString()!,
                JsonValueKind.Number => Number(name, v),
                _ => throw new FormatException($"\"{name}\": anyOf takes strings and numbers."),
            }).ToList()),
        _ => throw new FormatException($"\"{name}\" must be a string, a number, null, {{\"contains\": ...}} or {{\"anyOf\": [...]}}."),
    };

    private static string Number(string name, JsonElement value) =>
        value.TryGetInt64(out var whole)
            ? whole.ToString(CultureInfo.InvariantCulture)
            : throw new FormatException($"\"{name}\": numbers are whole (amounts in cents).");
}
