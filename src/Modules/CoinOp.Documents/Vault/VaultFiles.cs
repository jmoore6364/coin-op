using CoinOp.Documents.Receipts;

namespace CoinOp.Documents.Vault;

/// <summary>
/// What an Inventory file may be (#25): a PDF, a PNG or JPEG image, or a common office document, up to <see cref="MaxBytes"/>.
/// The type comes from the file's first bytes; the name only tells apart office formats that share a container
/// (Word, Excel and PowerPoint files are all ZIP or all OLE inside). The browser's content type is never used.
/// </summary>
public static class VaultFiles
{
    public const long MaxBytes = 25 * 1024 * 1024;

    /// <summary>Enough of the file's start to recognise every allowed type.</summary>
    public const int HeaderBytes = 16;

    public const string Pdf = "application/pdf";
    public const string Png = "image/png";
    public const string Jpeg = "image/jpeg";
    public const string Docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    public const string Xlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    public const string Pptx = "application/vnd.openxmlformats-officedocument.presentationml.presentation";
    public const string Doc = "application/msword";
    public const string Xls = "application/vnd.ms-excel";
    public const string Ppt = "application/vnd.ms-powerpoint";

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] ZipSignature = [0x50, 0x4B, 0x03, 0x04];
    private static readonly byte[] OleSignature = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    private static readonly Dictionary<string, string> ZipOffice = new(StringComparer.OrdinalIgnoreCase)
    {
        [".docx"] = Docx,
        [".xlsx"] = Xlsx,
        [".pptx"] = Pptx,
    };

    private static readonly Dictionary<string, string> OleOffice = new(StringComparer.OrdinalIgnoreCase)
    {
        [".doc"] = Doc,
        [".xls"] = Xls,
        [".ppt"] = Ppt,
    };

    /// <summary>The content type of the file, or null when it is none of the allowed types.</summary>
    public static string? Sniff(ReadOnlySpan<byte> header, string? fileName)
    {
        if (header.StartsWith("%PDF-"u8)) return Pdf;
        if (header.StartsWith(PngSignature)) return Png;
        if (header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF) return Jpeg;

        var extension = Path.GetExtension(fileName ?? "");
        if (header.StartsWith(ZipSignature)) return ZipOffice.GetValueOrDefault(extension);
        if (header.StartsWith(OleSignature)) return OleOffice.GetValueOrDefault(extension);
        return null;
    }

    /// <summary>The name to keep: no folders, no control characters, at most 120 characters, never empty.</summary>
    public static string CleanName(string? fileName) => ReceiptFiles.CleanName(fileName, fallback: "document");

    /// <summary>The title to show: the one given, trimmed, or else the file's name without its extension.</summary>
    public static string TitleOr(string? title, string fileName) =>
        string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(fileName) is { Length: > 0 } stem ? stem : fileName : title.Trim();
}
