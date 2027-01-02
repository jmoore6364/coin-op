using System.Text;
using System.Text.RegularExpressions;

namespace CoinOp.Contracts.Documents;

/// <summary>
/// Only the last four digits of an account or card number, an SSN, an EIN or other tax ID, a routing number or an ID
/// number are ever stored or shown. Text read from a receipt, a statement or any other document goes through here before
/// it is stored, logged or sent anywhere. One rule for every module (each module picks one of the two ways to write the
/// result, and uses it everywhere):
/// <list type="bullet">
/// <item>A run is digits joined by single spaces, dashes, dots, slashes or underscores (card numbers are printed
/// 4111 1111 …, 4111-1111-…, 4111.1111.… or 4111/1111/…; an SSN 000-45-6789 or 000 45 6789), and also by two or three
/// spaces or a dash with spaces around it ("123 - 45 - 6789", "4111  1111"), so spacing cannot split a number into short
/// pieces (#49). A dot followed by one or two final digits is a decimal point, not a joiner: "1234.56" is an amount (but
/// not in a run already joined by dots: an amount has one dot at most), and an amount after a space starts something new
/// ("Item 1234 56.78").</item>
/// <item>A run of more than four digits is masked, all but its last four.</item>
/// <item>A date stays as written: yyyy-MM-dd, MM-dd-yyyy or MM-dd-yy, with dashes, slashes or dots. Card groups are
/// never two digits long, so a date cannot hide part of a number.</item>
/// <item>After a label such as SSN, EIN, tax ID, account, routing, card, license, passport or ID, the number that follows
/// keeps only its last four digits even when letters are mixed in ("License A1B2C3D4E5") (#49).</item>
/// <item>In the bullet style only (documents, receipts): a reference such as an invoice number written letters, a year and
/// up to four digits ("INV-2027-0042") stays as written. It holds at most eight digits, fewer than any SSN, tax ID,
/// routing or card number, and it is not kept after a label above ("Acct-2027-1234" is masked). The folded style keeps
/// masking it, so the ledger's stored descriptions and payment matching read the same as before.</item>
/// </list>
/// </summary>
public static partial class AccountNumbers
{
    public const char Bullet = '•';

    /// <summary>The compact mark used when the digits are folded away: "••••1234".</summary>
    public const string Folded = "••••";

    /// <summary>
    /// Every masked digit becomes a bullet and the separators stay: "4111 1111 1111 1234" -> "•••• •••• •••• 1234".
    /// Used by receipts and documents (the intake worker and the Documents module).
    /// </summary>
    public static string? Mask(string? text) => Mask(text, fold: false);

    /// <summary>
    /// The masked part of a run folds into four bullets, so not even its length shows:
    /// "CARD 4111 1111 1111 1234" -> "CARD ••••1234". Used by the ledger (statements, PDF statements, the export).
    /// </summary>
    public static string? MaskFolded(string? text) => Mask(text, fold: true);

    private static string? Mask(string? text, bool fold)
    {
        if (string.IsNullOrEmpty(text) || !text.Any(char.IsAsciiDigit)) return text;

        var result = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            if (!char.IsAsciiDigit(text[i]))
            {
                result.Append(text[i++]);
                continue;
            }

            if (DateAt(text, i) is { } dateLength)
            {
                result.Append(text, i, dateLength);
                i += dateLength;
                continue;
            }

            if (!fold && ReferenceAt(text, i) is { } referenceLength)
            {
                result.Append(text, i, referenceLength);
                i += referenceLength;
                continue;
            }

            var end = RunEnd(text, i, out var digits);
            if (digits <= 4) result.Append(text, i, end - i);
            else if (fold)
            {
                result.Append(Folded);
                var kept = 0;
                var from = end;
                while (kept < 4) if (char.IsAsciiDigit(text[--from])) kept++;
                foreach (var c in text.AsSpan(from, end - from))
                    if (char.IsAsciiDigit(c)) result.Append(c);
            }
            else
            {
                var seen = 0;
                for (var j = i; j < end; j++)
                {
                    var c = text[j];
                    if (char.IsAsciiDigit(c)) result.Append(++seen > digits - 4 ? c : Bullet);
                    else result.Append(c);
                }
            }
            i = end;
        }
        return AfterLabels(result.ToString());
    }

    /// <summary>Where the run that starts at <paramref name="start"/> ends, and how many digits it holds.</summary>
    private static int RunEnd(string text, int start, out int digits)
    {
        var end = start;
        digits = 0;
        var dotted = false;
        while (end < text.Length)
        {
            var c = text[end];
            if (char.IsAsciiDigit(c))
            {
                digits++;
                end++;
                continue;
            }
            var joiner = JoinerLength(text, end);
            if (joiner == 0) break;
            var next = end + joiner;
            // A decimal point, unless the run is already joined by dots ("411.111.111.111.111.1" is one number: an amount
            // has one dot at most).
            if (joiner == 1 && c == '.' && !dotted && IsDecimals(text, next)) break;
            dotted |= joiner == 1 && c == '.';
            // A date or an amount after a space starts something new ("Invoice 1234 2026-12-25", "Item 1234 56.78").
            if (HasSpace(text, end, joiner) && (DateAt(text, next) is not null || IsAmount(text, next))) break;
            end = next;
        }
        return end;
    }

    /// <summary>
    /// How long the joiner at <paramref name="at"/> is (0: none): one space, dash, dot, slash or underscore; or two or three
    /// spaces; or a dash with up to two spaces on either side. A digit must follow.
    /// </summary>
    private static int JoinerLength(string text, int at)
    {
        if (at + 1 < text.Length && IsTightJoiner(text[at]) && char.IsAsciiDigit(text[at + 1])) return 1;

        var j = at;
        var before = 0;
        while (j < text.Length && IsSpace(text[j]) && before < 3) { j++; before++; }
        if (j < text.Length && IsDash(text[j]))
        {
            if (before > 2) return 0;
            j++;
            var after = 0;
            while (j < text.Length && IsSpace(text[j]) && after < 2) { j++; after++; }
            if (before + after == 0) return 0;
        }
        else if (before < 2) return 0;
        return j < text.Length && char.IsAsciiDigit(text[j]) ? j - at : 0;
    }

    private static bool IsTightJoiner(char c) => c is '.' or '/' or '_' || IsDash(c) || IsSpace(c);

    /// <summary>A hyphen, or a dash a document or a model may write instead (non-breaking hyphen, figure, en or em dash, minus).</summary>
    private static bool IsDash(char c) => c is '-' or '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2212';

    // Line breaks count too: a number split over lines is still one number (the worker folds lines into one before masking).
    private static bool IsSpace(char c) => c is ' ' or '\t' or '\r' or '\n' or '\u00A0' or '\u2007' or '\u202F';

    private static bool HasSpace(string text, int from, int length)
    {
        for (var k = from; k < from + length; k++) if (IsSpace(text[k])) return true;
        return false;
    }

    /// <summary>One or two digits that end the run: the cents of an amount.</summary>
    private static bool IsDecimals(string text, int from)
    {
        var n = 0;
        while (from + n < text.Length && char.IsAsciiDigit(text[from + n])) n++;
        if (n is < 1 or > 2) return false;
        return JoinerLength(text, from + n) == 0;
    }

    /// <summary>An amount starts at <paramref name="from"/>: digits, a dot and one or two final digits ("56.78").</summary>
    private static bool IsAmount(string text, int from)
    {
        var n = 0;
        while (from + n < text.Length && char.IsAsciiDigit(text[from + n])) n++;
        return n > 0 && from + n + 1 < text.Length && text[from + n] == '.' && IsDecimals(text, from + n + 1);
    }

    /// <summary>The length of a date that starts at <paramref name="start"/>, or null.</summary>
    private static int? DateAt(string text, int start)
    {
        // Only at the start of a run of digits.
        if (start > 0 && char.IsAsciiDigit(text[start - 1])) return null;
        var m = Date().Match(text, start);
        if (!m.Success || m.Index != start) return null;
        var month = int.Parse(m.Groups["m"].Value);
        var day = int.Parse(m.Groups["d"].Value);
        // Day and month either way round (12-25-2026 or 25-12-2026).
        var valid = (month is >= 1 and <= 12 && day is >= 1 and <= 31) || (day is >= 1 and <= 12 && month is >= 1 and <= 31);
        return valid ? m.Length : null;
    }

    /// <summary>
    /// The length of a reference such as "INV-2027-0042" whose digits start at <paramref name="start"/>, or null: one to eight
    /// letters that are not a label of a sensitive number, a dash, a year from 1900 to 2099, a dash and one to four digits,
    /// with nothing more joined on.
    /// </summary>
    private static int? ReferenceAt(string text, int start)
    {
        if (start < 2 || text[start - 1] != '-' || !char.IsAsciiLetter(text[start - 2])) return null;
        var from = start - 2;
        while (from > 0 && char.IsAsciiLetter(text[from - 1])) from--;
        if (from > 0 && char.IsAsciiLetterOrDigit(text[from - 1])) return null;
        var prefix = text[from..(start - 1)];
        if (prefix.Length > 8 || IsLabel(prefix)) return null;

        var m = Reference().Match(text, start);
        if (!m.Success || m.Index != start) return null;
        var end = start + m.Length;
        return end < text.Length && (JoinerLength(text, end) > 0 || char.IsAsciiLetterOrDigit(text[end])) ? null : m.Length;
    }

    /// <summary>
    /// After a label of a sensitive number, the number that follows keeps only its last four digits, even when letters are
    /// mixed in or it was only partly masked. Runs on text the digit runs were already masked in, so bullets count as part of
    /// the number but not as digits.
    /// </summary>
    private static string AfterLabels(string text)
    {
        StringBuilder? result = null;
        var copied = 0;
        foreach (Match label in Label().Matches(text))
        {
            if (label.Index < copied) continue;
            var (start, end) = NumberAfter(text, label.Index + label.Length);
            if (end <= start) continue;
            var digits = 0;
            for (var k = start; k < end; k++) if (char.IsAsciiDigit(text[k])) digits++;
            if (digits <= 4) continue;

            result ??= new StringBuilder(text.Length);
            result.Append(text, copied, start - copied);
            var seen = 0;
            for (var k = start; k < end; k++)
            {
                var c = text[k];
                result.Append(char.IsAsciiDigit(c) && ++seen <= digits - 4 ? Bullet : c);
            }
            copied = end;
        }
        if (result is null) return text;
        result.Append(text, copied, text.Length - copied);
        return result.ToString();
    }

    /// <summary>
    /// The number after a label: past any "number", "no.", "#" or ":", pieces of letters, digits and bullets that each hold
    /// at least one digit or bullet, joined as a run is joined. A date ends it.
    /// </summary>
    private static (int Start, int End) NumberAfter(string text, int from)
    {
        var filler = Filler().Match(text, from);
        var start = filler.Success && filler.Index == from ? from + filler.Length : from;
        var end = start;
        var at = start;
        while (at < text.Length)
        {
            if (char.IsAsciiDigit(text[at]) && DateAt(text, at) is not null) break;
            var piece = at;
            var hasNumber = false;
            while (piece < text.Length && (char.IsAsciiLetterOrDigit(text[piece]) || text[piece] == Bullet))
            {
                hasNumber |= char.IsAsciiDigit(text[piece]) || text[piece] == Bullet;
                piece++;
            }
            if (piece == at || !hasNumber) break;
            end = piece;
            if (piece >= text.Length) break;
            var joiner = JoinerLength(text, piece);
            if (joiner == 0 && (IsTightJoiner(text[piece]) || IsSpace(text[piece])) && piece + 1 < text.Length
                && (char.IsAsciiLetter(text[piece + 1]) || text[piece + 1] == Bullet))
                joiner = 1;
            if (joiner == 0) break;
            at = piece + joiner;
        }
        return (start, end);
    }

    private static bool IsLabel(string word) => Label().Match(word) is { Success: true } m && m.Length == word.Length;

    // yyyy-MM-dd, or MM-dd-yyyy / MM-dd-yy; the same separator twice; not glued to more digits.
    [GeneratedRegex(@"\G(?:(?<y>\d{4})(?<s>[-/.])(?<m>\d{1,2})\k<s>(?<d>\d{1,2})|(?<m>\d{1,2})(?<s>[-/.])(?<d>\d{1,2})\k<s>(?<y>\d{4}|\d{2}))(?!\d)(?![-/.]\d)")]
    private static partial Regex Date();

    [GeneratedRegex(@"\G(?:19|20)\d{2}-\d{1,4}")]
    private static partial Regex Reference();

    // Labels of the numbers that are never kept whole. Whole words only, any case.
    [GeneratedRegex(@"(?<![A-Za-z])(?:SSN|SSA|social\s+security|ITIN|FEIN|EIN|TIN|tax\s*payer\s+id(?:entification)?|tax\s+id(?:entification)?|employer\s+id(?:entification)?|routing|ABA|RTN|acct|account|a/c|IBAN|card|license|licence|DLN?|passport|ID)(?![A-Za-z])", RegexOptions.IgnoreCase)]
    private static partial Regex Label();

    [GeneratedRegex(@"\G(?:[\s:#.]*(?:number|num|nos?|nr)\b\.?)?[\s:#.]*(?:is\s+)?", RegexOptions.IgnoreCase)]
    private static partial Regex Filler();
}
