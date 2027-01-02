namespace CoinOp.Intake.Eval.Tests;

// expected.json (#51): what each sample's reader should get right.
public sealed class ExpectedDocumentTests
{
    [Fact]
    public void Reads_the_kind_the_declared_type_and_each_rule()
    {
        var expected = ExpectedDocument.Parse("""
            {
              // comments and trailing commas are allowed, for hand-written files
              "kind": "contract",
              "declaredType": "Contract",
              "fields": {
                "clientName": "Sample Client",
                "amountCents": 450000,
                "noticeDate": null,
                "noticeTerms": { "contains": "60 days" },
                "billingKind": { "anyOf": ["Retainer", 1] },
              },
            }
            """);

        expected.Kind.ShouldBe("Contract");
        expected.DeclaredType.ShouldBe("Contract");
        expected.Fields.ShouldBe(
        [
            new ExpectedField("clientName", MatchRule.Equals, ["Sample Client"]),
            new ExpectedField("amountCents", MatchRule.Equals, ["450000"]),
            new ExpectedField("noticeDate", MatchRule.Absent, []),
            new ExpectedField("noticeTerms", MatchRule.Contains, ["60 days"]),
            new ExpectedField("billingKind", MatchRule.AnyOf, ["Retainer", "1"]),
        ], ignoreOrder: false, comparer: new FieldComparer());
    }

    [Fact]
    public void Fields_and_declared_type_are_optional() =>
        ExpectedDocument.Parse("""{ "kind": "BankStatement" }""").ShouldSatisfyAllConditions(
            e => e.Fields.ShouldBeEmpty(),
            e => e.DeclaredType.ShouldBeNull());

    [Theory]
    [InlineData("not json", "not valid JSON")]
    [InlineData("[]", "must be an object")]
    [InlineData("""{ "fields": {} }""", "needs \"kind\"")]
    [InlineData("""{ "kind": "Lease" }""", "\"kind\" must be one of")]
    [InlineData("""{ "kind": "Other", "fields": [] }""", "\"fields\" must be an object")]
    [InlineData("""{ "kind": "Other", "fields": { "title": true } }""", "\"title\" must be")]
    [InlineData("""{ "kind": "Other", "fields": { "amountCents": 12.5 } }""", "numbers are whole")]
    [InlineData("""{ "kind": "Other", "fields": { "title": { "anyOf": [true] } } }""", "anyOf takes strings and numbers")]
    public void A_file_that_is_not_the_right_shape_says_why(string json, string reason) =>
        Should.Throw<FormatException>(() => ExpectedDocument.Parse(json)).Message.ShouldContain(reason);

    private sealed class FieldComparer : IEqualityComparer<ExpectedField>
    {
        public bool Equals(ExpectedField? x, ExpectedField? y) =>
            x is not null && y is not null && x.Name == y.Name && x.Rule == y.Rule && x.Values.SequenceEqual(y.Values);
        public int GetHashCode(ExpectedField obj) => obj.Name.GetHashCode(StringComparison.Ordinal);
    }
}
