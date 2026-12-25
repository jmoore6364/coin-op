using System.Text;
using CoinOp.Documents.Mail;

namespace CoinOp.Api.IntegrationTests;

// Which parts of an email become receipts (#18), and how Gmail's JSON is read. Pure logic, made-up mail.
public sealed class MailReceiptsTests
{
    private static MailMessage Message(string subject = "Sample Store order", string? html = null, string? text = null, params MailAttachment[] attachments) =>
        new("m1", subject, null, html, text, attachments);

    private static MailAttachment Attached(string name, byte[] content, bool inline = false) => new(name, "application/octet-stream", content, inline);

    [Fact]
    public void Attached_photos_and_pdfs_are_the_receipts_typed_by_content()
    {
        var files = MailReceipts.FilesOf(Message(html: "<p>body</p>", attachments:
        [
            Attached("invoice.pdf", ReceiptFilesTests.PdfBytes),
            Attached("photo", ReceiptFilesTests.JpegBytes),
            Attached("logo.png", ReceiptFilesTests.PngBytes, inline: true),
            Attached("notes.txt", "hello"u8.ToArray()),
            Attached("empty.pdf", []),
        ]));

        files.Select(f => (f.FileName, f.ContentType)).ShouldBe([("invoice.pdf", "application/pdf"), ("photo.jpg", "image/jpeg")]);
    }

    [Fact]
    public void Without_a_receipt_attachment_the_html_body_then_the_text_body_is_the_receipt()
    {
        var html = MailReceipts.FilesOf(Message("Sample Cafe receipt", html: "<p>Coffee</p>", text: "Coffee", attachments: [Attached("logo.png", ReceiptFilesTests.PngBytes, inline: true)])).Single();
        html.FileName.ShouldBe("Sample Cafe receipt.html");
        html.ContentType.ShouldBe("text/html");
        Encoding.UTF8.GetString(html.Content).ShouldBe("<p>Coffee</p>");

        var text = MailReceipts.FilesOf(Message("Order 1.5", text: "Coffee")).Single();
        text.FileName.ShouldBe("Order 1.5.txt");
        text.ContentType.ShouldBe("text/plain");

        MailReceipts.FilesOf(Message(html: "  ", text: "")).ShouldBeEmpty();
        MailReceipts.FilesOf(Message("", html: "<p>x</p>")).Single().FileName.ShouldBe("Email receipt.html");
    }

    [Fact]
    public void Card_and_account_numbers_never_reach_a_file_name()
    {
        MailReceipts.FilesOf(Message("Card 4111 1111 1111 1234 charged", text: "x")).Single().FileName.ShouldBe("Card ••••1234 charged.txt");
        MailReceipts.FilesOf(Message(attachments: [Attached("statement-000123456789.pdf", ReceiptFilesTests.PdfBytes)])).Single()
            .FileName.ShouldBe("statement-••••6789.pdf");
        MailReceipts.Mask("Order 1234 on 12/25").ShouldBe("Order 1234 on 12/25");
        MailReceipts.Mask("Subject: Re/Fwd: a/b").ShouldBe("Subject: Re/Fwd: a/b");
        MailReceipts.FilesOf(Message("Fwd: Re: a/b receipt", text: "x")).Single().FileName.ShouldBe("Fwd: Re: a-b receipt.txt");
    }

    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Fact]
    public void Reads_a_gmail_message_tree()
    {
        var message = new GmailMessage("abc", "1767225600000", new GmailPart("multipart/mixed", "", [new GmailHeader("Subject", " Your Sample Store order ")], null,
        [
            new GmailPart("multipart/alternative", "", null, null,
            [
                new GmailPart("text/plain", "", null, new GmailBody(null, 5, B64("Thanks ~ ok?")), null),
                new GmailPart("text/html", "", null, new GmailBody(null, 5, B64("<p>Thanks ~ ok?</p>")), null),
            ]),
            new GmailPart("application/pdf", "invoice.pdf", [new GmailHeader("Content-Disposition", "attachment; filename=\"invoice.pdf\"")], new GmailBody("att-1", 900, null), null),
            new GmailPart("image/png", "logo.png", [new GmailHeader("content-disposition", "inline; filename=logo.png")], new GmailBody("att-2", 90, null), null),
        ]));

        var read = GmailParts.Read(message);

        read.Subject.ShouldBe("Your Sample Store order");
        read.ReceivedAt.ShouldBe(DateTimeOffset.FromUnixTimeMilliseconds(1767225600000));
        read.Text.ShouldBe("Thanks ~ ok?");
        read.Html.ShouldBe("<p>Thanks ~ ok?</p>");
        read.Attachments.ShouldBe([
            new GmailAttachmentPart("invoice.pdf", "application/pdf", "att-1", null, Inline: false),
            new GmailAttachmentPart("logo.png", "image/png", "att-2", null, Inline: true),
        ]);
    }

    [Fact]
    public void Decodes_base64url_with_or_without_padding()
    {
        GmailParts.Decode(B64("a")).ShouldBe("a"u8.ToArray());
        GmailParts.Decode(B64("ab")).ShouldBe("ab"u8.ToArray());
        GmailParts.Decode(B64("abc")).ShouldBe("abc"u8.ToArray());
        GmailParts.Decode("_-8=").ShouldBe(Convert.FromBase64String("/+8="));
    }

    [Fact]
    public void The_sign_in_link_asks_for_read_only_gmail_with_pkce()
    {
        var options = Microsoft.Extensions.Options.Options.Create(new MailOptions { ClientId = "sample-client-id", ClientSecret = "sample-secret" });
        var gmail = new GmailProvider(new HttpClient(), options);

        gmail.IsConfigured.ShouldBeTrue();
        var url = gmail.AuthorizationUrl("st ate", "http://localhost:4310/api/documents/mailbox/callback", "challenge");

        url.GetLeftPart(UriPartial.Path).ShouldBe("https://accounts.google.com/o/oauth2/v2/auth");
        var query = url.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
        query["scope"].ShouldBe("https://www.googleapis.com/auth/gmail.readonly");
        query["client_id"].ShouldBe("sample-client-id");
        query["access_type"].ShouldBe("offline");
        query["code_challenge"].ShouldBe("challenge");
        query["code_challenge_method"].ShouldBe("S256");
        query["state"].ShouldBe("st ate");
        query["redirect_uri"].ShouldBe("http://localhost:4310/api/documents/mailbox/callback");

        new GmailProvider(new HttpClient(), Microsoft.Extensions.Options.Options.Create(new MailOptions())).IsConfigured.ShouldBeFalse();
    }
}
