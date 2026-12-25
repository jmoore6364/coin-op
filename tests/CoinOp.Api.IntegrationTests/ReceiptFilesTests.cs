using System.Text;
using CoinOp.Documents.Receipts;

namespace CoinOp.Api.IntegrationTests;

// Receipts (#17): what a receipt file may be, read from its first bytes. Pure rules, no database.
public sealed class ReceiptFilesTests
{
    public static byte[] JpegBytes => [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, .. "JFIF"u8, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01];
    public static byte[] PngBytes => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, .. "IHDR"u8];
    public static byte[] PdfBytes => Encoding.ASCII.GetBytes("%PDF-1.7\n% sample receipt\n");
    public static byte[] Heic(string brand = "heic") => [0x00, 0x00, 0x00, 0x18, .. "ftyp"u8, .. Encoding.ASCII.GetBytes(brand), 0x00, 0x00, 0x00, 0x00, .. "mif1"u8];

    [Fact]
    public void Recognises_each_allowed_type_by_its_content()
    {
        ReceiptFiles.Sniff(JpegBytes).ShouldBe("image/jpeg");
        ReceiptFiles.Sniff(PngBytes).ShouldBe("image/png");
        ReceiptFiles.Sniff(PdfBytes).ShouldBe("application/pdf");
        ReceiptFiles.Sniff(Heic()).ShouldBe("image/heic");
        ReceiptFiles.Sniff(Heic("heix")).ShouldBe("image/heic");
        ReceiptFiles.Sniff(Heic("mif1")).ShouldBe("image/heif");
    }

    [Theory]
    [InlineData("")]
    [InlineData("Date,Description,Amount\n")]
    [InlineData("<html><script>alert(1)</script>")]
    [InlineData("GIF89a")]
    [InlineData("PK\u0003\u0004")]
    public void Refuses_anything_else(string content) =>
        ReceiptFiles.Sniff(Encoding.Latin1.GetBytes(content)).ShouldBeNull();

    [Fact]
    public void Refuses_other_iso_media_like_video_and_avif() =>
        new[] { Heic("isom"), Heic("mp42"), Heic("avif"), Heic("qt  ") }
            .ShouldAllBe(bytes => ReceiptFiles.Sniff(bytes) == null);

    [Fact]
    public void Refuses_a_truncated_header()
    {
        ReceiptFiles.Sniff(JpegBytes.AsSpan(0, 2)).ShouldBeNull();
        ReceiptFiles.Sniff(PngBytes.AsSpan(0, 7)).ShouldBeNull();
        ReceiptFiles.Sniff(Heic().AsSpan(0, 11)).ShouldBeNull();
    }

    [Theory]
    [InlineData("lunch.jpg", "lunch.jpg")]
    [InlineData("C:\\Users\\someone\\Pictures\\lunch.jpg", "lunch.jpg")]
    [InlineData("../../etc/receipt.pdf", "receipt.pdf")]
    [InlineData("  spaced.png  ", "spaced.png")]
    [InlineData("bad\u0000\u0007name.pdf", "badname.pdf")]
    [InlineData("", "receipt")]
    [InlineData(null, "receipt")]
    [InlineData("folder/", "receipt")]
    public void Keeps_only_the_plain_file_name(string? given, string kept) =>
        ReceiptFiles.CleanName(given).ShouldBe(kept);

    [Fact]
    public void Shortens_a_long_name_but_keeps_its_extension()
    {
        var name = ReceiptFiles.CleanName(new string('a', 300) + ".heic");
        name.Length.ShouldBe(120);
        name.ShouldEndWith(".heic");
    }
}
