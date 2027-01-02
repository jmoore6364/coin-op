using System.Globalization;
using System.Text;

namespace CoinOp.Intake.Eval;

/// <summary>
/// Writes a one-page, text-only PDF (Helvetica, US Letter) with no library: enough for the made-up sample documents of the
/// evaluation set (#51). The first line is a bold heading. Only printable ASCII is written; anything else becomes '?'.
/// </summary>
public static class SimplePdf
{
    public const int MaxLines = 48;
    public const int MaxLineLength = 95;

    public static byte[] Write(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) throw new ArgumentException("A page needs at least one line.", nameof(lines));
        if (lines.Count > MaxLines) throw new ArgumentException($"At most {MaxLines} lines fit on the page.", nameof(lines));
        var tooLong = lines.FirstOrDefault(l => l.Length > MaxLineLength);
        if (tooLong is not null) throw new ArgumentException($"A line is longer than {MaxLineLength} characters: {tooLong}", nameof(lines));

        var content = new StringBuilder();
        content.Append("BT\n/F2 16 Tf\n72 730 Td\n").Append('(').Append(Escape(lines[0])).Append(") Tj\n");
        content.Append("/F1 11 Tf\n15 TL\nT*\n");
        foreach (var line in lines.Skip(1)) content.Append('(').Append(Escape(line)).Append(") '\n");
        content.Append("ET\n");
        var stream = content.ToString();

        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 5 0 R /F2 6 0 R >> >> /Contents 4 0 R >>",
            $"<< /Length {stream.Length.ToString(CultureInfo.InvariantCulture)} >>\nstream\n{stream}endstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>",
        ];

        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = pdf.Length;
        pdf.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) pdf.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        pdf.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        // Every character is ASCII, so string offsets are byte offsets.
        return Encoding.ASCII.GetBytes(pdf.ToString());
    }

    /// <summary>A PDF string literal's text: backslash and parentheses escaped, anything not printable ASCII replaced.</summary>
    internal static string Escape(string text)
    {
        var escaped = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is '\\' or '(' or ')') escaped.Append('\\').Append(c);
            else if (c is >= ' ' and <= '~') escaped.Append(c);
            else escaped.Append('?');
        }
        return escaped.ToString();
    }
}
