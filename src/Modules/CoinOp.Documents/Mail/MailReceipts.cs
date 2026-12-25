using System.Text;
using System.Text.RegularExpressions;
using CoinOp.Documents.Receipts;

namespace CoinOp.Documents.Mail;

/// <summary>A file to store as a receipt, made from part of an email.</summary>
public sealed record MailReceiptFile(string FileName, string ContentType, byte[] Content);

/// <summary>
/// Which parts of an email become receipts (#18). Attached photos and PDFs do, each one a receipt, checked by
/// their content like an upload. When there is none, the message itself is the receipt: its HTML body, or
/// its text body. Inline images (logos) are never receipts on their own.
/// </summary>
public static partial class MailReceipts
{
    public const string Html = "text/html";
    public const string Text = "text/plain";

    public static IReadOnlyList<MailReceiptFile> FilesOf(MailMessage message)
    {
        var attached = new List<MailReceiptFile>();
        foreach (var a in message.Attachments)
        {
            if (a.Inline || a.Content.Length == 0 || a.Content.Length > ReceiptFiles.MaxBytes) continue;
            var header = a.Content.AsSpan(0, Math.Min(a.Content.Length, ReceiptFiles.HeaderBytes));
            if (ReceiptFiles.Sniff(header) is not { } type) continue;
            attached.Add(new MailReceiptFile(NameOf(a.FileName, Extension(type)), type, a.Content));
        }
        if (attached.Count > 0) return attached;

        var subject = string.IsNullOrWhiteSpace(message.Subject) ? "Email receipt" : message.Subject;
        if (!string.IsNullOrWhiteSpace(message.HtmlBody))
            return [new MailReceiptFile(NameOf(subject, ".html", replaceExtension: true), Html, Bytes(message.HtmlBody))];
        if (!string.IsNullOrWhiteSpace(message.TextBody))
            return [new MailReceiptFile(NameOf(subject, ".txt", replaceExtension: true), Text, Bytes(message.TextBody))];
        return [];
    }

    /// <summary>
    /// Masks digit runs longer than four (spaces or dashes between groups count as one run), keeping only the last
    /// four: a card or account number in a subject or file name never reaches a stored name.
    /// </summary>
    public static string Mask(string text) =>
        LongDigitRun().Replace(text, m => "••••" + new string(m.Value.Where(char.IsAsciiDigit).ToArray())[^4..]);

    private static string NameOf(string? name, string extension, bool replaceExtension = false)
    {
        var masked = Mask(name ?? "");
        // A subject is not a file name: "Your order 1.5" must not lose ".5".
        var stem = replaceExtension ? masked : Path.GetFileNameWithoutExtension(masked.Replace('\\', '/').Split('/')[^1]);
        var current = replaceExtension ? "" : Path.GetExtension(masked);
        var keep = current.Length > 0 && current.Length <= 10 ? current : extension;
        return ReceiptFiles.CleanName(stem.Replace('/', '-').Replace('\\', '-').Trim() is { Length: > 0 } s
            ? Clip(s, 100) + keep
            : "receipt" + keep);
    }

    private static string Clip(string s, int max) => s.Length > max ? s[..max].TrimEnd() : s;

    private static string Extension(string contentType) => contentType switch
    {
        ReceiptFiles.Jpeg => ".jpg",
        ReceiptFiles.Png => ".png",
        ReceiptFiles.Heic => ".heic",
        ReceiptFiles.Heif => ".heif",
        _ => ".pdf",
    };

    private static byte[] Bytes(string body) => Encoding.UTF8.GetBytes(body);

    [GeneratedRegex(@"\d(?:[ -]?\d){4,}")]
    private static partial Regex LongDigitRun();
}
