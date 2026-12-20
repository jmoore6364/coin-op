using System.Text.Json;
using System.Text.Json.Nodes;

namespace CoinOp.Api.IntegrationTests;

/// <summary>
/// The Angular client is generated from web/coinop-app/openapi/coinop.json. This test fails
/// when the API changes without regenerating it. To accept a change, run the tests with
/// UPDATE_OPENAPI_SNAPSHOT=1, then `npm run api` in web/coinop-app.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class OpenApiContractTests(ApiFactory factory)
{
    [Fact]
    public async Task OpenApi_document_matches_the_committed_snapshot()
    {
        var json = await factory.CreateClient().GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken);
        var actual = Normalize(json);
        var snapshot = Path.Combine(RepoRoot(), "web", "coinop-app", "openapi", "coinop.json");

        if (Environment.GetEnvironmentVariable("UPDATE_OPENAPI_SNAPSHOT") == "1" || !File.Exists(snapshot))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);
            await File.WriteAllTextAsync(snapshot, actual, TestContext.Current.CancellationToken);
        }

        // Line endings are compared as \n: a Windows checkout (core.autocrlf) turns the snapshot's into \r\n.
        var expected = (await File.ReadAllTextAsync(snapshot, TestContext.Current.CancellationToken)).ReplaceLineEndings("\n");
        actual.ReplaceLineEndings("\n").ShouldBe(expected,"OpenAPI changed. Rerun with UPDATE_OPENAPI_SNAPSHOT=1 and regenerate the Angular client.");
    }

    private static string Normalize(string json)
    {
        var node = JsonNode.Parse(json)!;
        node["servers"]?.AsArray().Clear(); // test server URL differs from Aspire's
        return node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).ReplaceLineEndings("\n") + "\n";
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CoinOp.slnx")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("Could not find CoinOp.slnx above the test output folder.");
    }
}
