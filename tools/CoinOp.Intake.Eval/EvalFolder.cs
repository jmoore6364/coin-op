namespace CoinOp.Intake.Eval;

/// <summary>One sample: a folder with one document file and its expected.json. <see cref="Error"/> says why it cannot be run.</summary>
public sealed record EvalSample(string Name, string? DocumentPath, string? ContentType, ExpectedDocument? Expected, string? Error);

/// <summary>
/// The evaluation folder (#51), outside the repo: %LOCALAPPDATA%\CoinOp\eval unless <c>--folder</c> or COINOP_INTAKE_EVAL_DIR
/// says otherwise. Every folder under it (at any depth) that holds an expected.json is one sample; the one other file in it is
/// the document.
/// </summary>
public static class EvalFolder
{
    public const string FolderVariable = "COINOP_INTAKE_EVAL_DIR";

    public static string DefaultPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CoinOp", "eval");

    /// <summary>The folder to use: the argument, else the variable, else the default.</summary>
    public static string Resolve(string? argument, string? variable) =>
        Path.GetFullPath(argument is { Length: > 0 } a ? a : variable is { Length: > 0 } v ? v : DefaultPath());

    /// <summary>The content type the worker would be given for a file, or null for one it cannot read.</summary>
    public static string? ContentTypeOf(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".txt" => "text/plain",
        _ => null,
    };

    /// <summary>Every sample under <paramref name="root"/>, sorted by name. A sample that is not usable comes back with its error.</summary>
    public static IReadOnlyList<EvalSample> Load(string root)
    {
        if (!Directory.Exists(root)) return [];
        return Directory.EnumerateFiles(root, ExpectedDocument.FileName, SearchOption.AllDirectories)
            .Select(Path.GetDirectoryName)
            .OfType<string>()
            .Select(dir => LoadOne(root, dir))
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static EvalSample LoadOne(string root, string dir)
    {
        var name = Path.GetRelativePath(root, dir).Replace('\\', '/');
        ExpectedDocument expected;
        try
        {
            expected = ExpectedDocument.Parse(File.ReadAllText(Path.Combine(dir, ExpectedDocument.FileName)));
        }
        catch (FormatException e)
        {
            return new EvalSample(name, null, null, null, e.Message);
        }

        var documents = Directory.EnumerateFiles(dir)
            .Where(f => !string.Equals(Path.GetFileName(f), ExpectedDocument.FileName, StringComparison.OrdinalIgnoreCase))
            .Where(f => !Path.GetFileName(f).StartsWith('.'))
            .ToList();
        if (documents.Count != 1)
            return new EvalSample(name, null, null, expected,
                $"needs exactly one document file beside expected.json, found {documents.Count}.");
        var type = ContentTypeOf(documents[0]);
        if (type is null)
            return new EvalSample(name, null, null, expected, "the document must be a .pdf, .png, .jpg or .txt file.");
        return new EvalSample(name, documents[0], type, expected, null);
    }
}
