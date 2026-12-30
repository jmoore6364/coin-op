using System.Security.Cryptography;
using System.Text;
using CoinOp.Documents.Vault;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace CoinOp.Api.IntegrationTests;

// Inventory (#25): which files are allowed, and the encryption at rest. Pure rules, no database.
public sealed class VaultFilesTests
{
    private static readonly byte[] Zip = [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x06, 0x00, 0, 0, 0, 0, 0, 0, 0, 0];
    private static readonly byte[] Ole = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0, 0, 0, 0, 0, 0, 0, 0];

    [Fact]
    public void Recognises_pdf_and_images_by_content_whatever_the_name()
    {
        VaultFiles.Sniff(ReceiptFilesTests.PdfBytes, "scan.jpg").ShouldBe("application/pdf");
        VaultFiles.Sniff(ReceiptFilesTests.PngBytes, null).ShouldBe("image/png");
        VaultFiles.Sniff(ReceiptFilesTests.JpegBytes, "photo.pdf").ShouldBe("image/jpeg");
    }

    [Theory]
    [InlineData("agreement.docx", VaultFiles.Docx)]
    [InlineData("BUDGET.XLSX", VaultFiles.Xlsx)]
    [InlineData("deck.pptx", VaultFiles.Pptx)]
    public void Tells_office_files_apart_by_their_name_once_the_content_is_a_zip(string name, string type) =>
        VaultFiles.Sniff(Zip, name).ShouldBe(type);

    [Theory]
    [InlineData("old.doc", VaultFiles.Doc)]
    [InlineData("old.xls", VaultFiles.Xls)]
    [InlineData("old.ppt", VaultFiles.Ppt)]
    public void And_older_office_files_once_the_content_is_ole(string name, string type) =>
        VaultFiles.Sniff(Ole, name).ShouldBe(type);

    [Theory]
    [InlineData("archive.zip")]
    [InlineData("installer.jar")]
    [InlineData("agreement.doc")]
    [InlineData(null)]
    public void Refuses_a_zip_that_does_not_say_it_is_a_modern_office_file(string? name) =>
        VaultFiles.Sniff(Zip, name).ShouldBeNull();

    [Fact]
    public void Refuses_office_names_on_other_content() =>
        new[] { "Date,Amount\n", "<html><script>alert(1)</script>", "GIF89a", "" }
            .ShouldAllBe(text => VaultFiles.Sniff(Encoding.Latin1.GetBytes(text), "agreement.docx") == null);

    [Theory]
    [InlineData("Sample W-9.pdf", null, "Sample W-9")]
    [InlineData("Sample W-9.pdf", "   ", "Sample W-9")]
    [InlineData("Sample W-9.pdf", "  Acme W-9 2026 ", "Acme W-9 2026")]
    [InlineData(".pdf", null, ".pdf")]
    public void The_title_defaults_to_the_file_name(string fileName, string? title, string shown) =>
        VaultFiles.TitleOr(title, fileName).ShouldBe(shown);

    [Fact]
    public void Keeps_only_the_plain_file_name()
    {
        VaultFiles.CleanName("C:\\Users\\someone\\Documents\\w9.pdf").ShouldBe("w9.pdf");
        VaultFiles.CleanName("").ShouldBe("document");
    }

    private static VaultKey Key(byte seed) => VaultKey.FromBase64(Convert.ToBase64String(Enumerable.Range(seed, 32).Select(i => (byte)i).ToArray()), "test");

    [Fact]
    public void Encrypts_with_a_fresh_nonce_and_decrypts_back()
    {
        var key = Key(1);
        var aad = VaultCipher.AssociatedData("local", Guid.NewGuid(), 1);
        var plain = Encoding.ASCII.GetBytes("%PDF-1.7 a sample document");

        var once = VaultCipher.Encrypt(plain, key, aad);
        var twice = VaultCipher.Encrypt(plain, key, aad);

        once.ShouldNotBe(twice);
        Encoding.Latin1.GetString(once).ShouldNotContain("sample document");
        VaultCipher.Decrypt(once, key, aad).ShouldBe(plain);
        VaultCipher.Decrypt(twice, key, aad).ShouldBe(plain);
        VaultCipher.Decrypt(VaultCipher.Encrypt([], key, aad), key, aad).ShouldBeEmpty();
    }

    [Fact]
    public void Refuses_another_key_other_associated_data_or_a_changed_blob()
    {
        var id = Guid.NewGuid();
        var aad = VaultCipher.AssociatedData("local", id, 1);
        var blob = VaultCipher.Encrypt("secret"u8, Key(1), aad);

        Should.Throw<CryptographicException>(() => VaultCipher.Decrypt(blob, Key(2), aad));
        Should.Throw<CryptographicException>(() => VaultCipher.Decrypt(blob, Key(1), VaultCipher.AssociatedData("local", id, 2)));
        Should.Throw<CryptographicException>(() => VaultCipher.Decrypt(blob, Key(1), VaultCipher.AssociatedData("other", id, 1)));
        var changed = blob.ToArray();
        changed[^1] ^= 1;
        Should.Throw<CryptographicException>(() => VaultCipher.Decrypt(changed, Key(1), aad));
        Should.Throw<CryptographicException>(() => VaultCipher.Decrypt(blob.AsSpan(0, 10), Key(1), aad));
    }

    [Fact]
    public void A_key_must_be_32_bytes_of_base64_and_the_message_never_repeats_it()
    {
        var notBase64 = Should.Throw<InvalidOperationException>(() => VaultKey.FromBase64("not-a-key!", "Documents:EncryptionKey"));
        notBase64.Message.ShouldNotContain("not-a-key!");
        var shortKey = Convert.ToBase64String(new byte[16]);
        var tooShort = Should.Throw<InvalidOperationException>(() => VaultKey.FromBase64(shortKey, "Documents:EncryptionKey"));
        tooShort.Message.ShouldContain("16 bytes");
        tooShort.Message.ShouldNotContain(shortKey);
    }

    [Fact]
    public void The_key_id_is_stable_and_differs_between_keys()
    {
        Key(1).Id.ShouldBe(Key(1).Id);
        Key(1).Id.ShouldNotBe(Key(2).Id);
        Key(1).Id.ShouldMatch("^k[0-9a-f]{12}$");
    }

    private static IConfiguration Settings(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private static IHostEnvironment Env(string name) => new FakeEnvironment { EnvironmentName = name };

    private static string NewFolder() => Path.Combine(Path.GetTempPath(), "coinop-vault-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void A_configured_key_is_current_and_previous_keys_still_open_older_files()
    {
        var current = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        var previous = Convert.ToBase64String(Enumerable.Range(50, 32).Select(i => (byte)i).ToArray());
        var folder = NewFolder();

        var ring = VaultKeyRing.FromConfiguration(
            Settings(("Documents:EncryptionKey", current), ("Documents:PreviousKeys:0", previous), ("Documents:KeyFolder", folder)),
            Env("Production"), NullLogger.Instance);

        ring.Current.Id.ShouldBe(VaultKey.FromBase64(current, "x").Id);
        ring.Find(VaultKey.FromBase64(previous, "x").Id).ShouldNotBeNull();
        ring.Find("k000000000000").ShouldBeNull();
        Directory.Exists(folder).ShouldBeFalse();
    }

    [Fact]
    public void Outside_development_a_missing_key_stops_the_app_rather_than_making_one()
    {
        var folder = NewFolder();
        var error = Should.Throw<InvalidOperationException>(() =>
            VaultKeyRing.FromConfiguration(Settings(("Documents:KeyFolder", folder)), Env("Production"), NullLogger.Instance));
        error.Message.ShouldContain("Documents:EncryptionKey is not set");
        Directory.Exists(folder).ShouldBeFalse();
    }

    [Fact]
    public void In_development_a_key_is_made_once_in_the_key_folder_and_kept()
    {
        var folder = NewFolder();
        try
        {
            var settings = Settings(("Documents:KeyFolder", folder));
            var first = VaultKeyRing.FromConfiguration(settings, Env("Development"), NullLogger.Instance);
            var again = VaultKeyRing.FromConfiguration(settings, Env("Development"), NullLogger.Instance);

            again.Current.Id.ShouldBe(first.Current.Id);
            var file = Path.Combine(folder, "documents.key");
            VaultKey.FromBase64(File.ReadAllText(file), "file").Id.ShouldBe(first.Current.Id);

            // Once a key is configured, files written with the Development key still open.
            var configured = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
            var later = VaultKeyRing.FromConfiguration(
                Settings(("Documents:KeyFolder", folder), ("Documents:EncryptionKey", configured)), Env("Development"), NullLogger.Instance);
            later.Current.Id.ShouldNotBe(first.Current.Id);
            later.Find(first.Current.Id).ShouldNotBeNull();
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    private sealed class FakeEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "CoinOp.Api";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
