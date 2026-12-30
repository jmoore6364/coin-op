using System.Text;

namespace CoinOp.Documents.Receipts;

/// <summary>
/// What a receipt file may be: a JPEG, PNG or HEIC photo, or a PDF, up to <see cref="MaxBytes"/>.
/// The type comes from the file's first bytes, never from its name or the browser's content type.
/// </summary>
public static class ReceiptFiles
{
    public const long MaxBytes = 15 * 1024 * 1024;

    /// <summary>Enough of the file's start to recognise every allowed type.</summary>
    public const int HeaderBytes = 16;

    public const string Jpeg = "image/jpeg";
    public const string Png = "image/png";
    public const string Heic = "image/heic";
    public const string Heif = "image/heif";
    public const string Pdf = "application/pdf";

    /// <summary>For the file picker's accept attribute; the server still checks the content.</summary>
    public static readonly string[] Accepted = [Jpeg, Png, Heic, Heif, Pdf];

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly string[] HeicBrands = ["heic", "heix", "hevc", "hevx", "heim", "heis", "hevm", "hevs"];
    private static readonly string[] HeifBrands = ["mif1", "msf1"];

    /// <summary>The content type the bytes are, or null when they are none of the allowed types.</summary>
    public static string? Sniff(ReadOnlySpan<byte> header)
    {
        if (header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF) return Jpeg;
        if (header.StartsWith(PngSignature)) return Png;
        if (header.StartsWith("%PDF-"u8)) return Pdf;

        // HEIF family: an ISO media "ftyp" box first, then the major brand.
        if (header.Length >= 12 && header.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            var brand = Encoding.ASCII.GetString(header.Slice(8, 4));
            if (HeicBrands.Contains(brand)) return Heic;
            if (HeifBrands.Contains(brand)) return Heif;
        }
        return null;
    }

    /// <summary>The name to keep: no folders, no control characters, at most 120 characters, never empty (<paramref name="fallback"/>).</summary>
    public static string CleanName(string? fileName, string fallback = "receipt")
    {
        var name = Path.GetFileName((fileName ?? "").Replace('\\', '/'));
        name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (name.Length > 120)
        {
            var ext = Path.GetExtension(name);
            name = ext.Length is > 0 and <= 10 ? name[..(120 - ext.Length)] + ext : name[..120];
        }
        return name.Length == 0 ? fallback : name;
    }
}
