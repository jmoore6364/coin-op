using System.Text;
using System.Text.RegularExpressions;

namespace CoinOp.Contracts.Documents;

/// <summary>
/// Only the last four digits of an account or card number are ever stored or shown. Text read from a receipt or a
/// statement goes through here before it is stored, logged or sent anywhere. One rule for every module (each module
/// picks one of the two ways to write the result, and uses it everywhere):
/// <list type="bullet">
/// <item>A run is digits joined by single spaces, dashes, dots or slashes (card numbers are printed 4111 1111 …,
/// 4111-1111-…, 4111.1111.… or 4111/1111/…). A dot followed by one or two final digits is a decimal point, not a
/// joiner: "1234.56" is an amount.</item>
/// <item>A run of more than four digits is masked, all but its last four.</item>
/// <item>A date stays as written: yyyy-MM-dd, MM-dd-yyyy or MM-dd-yy, with dashes, slashes or dots. Card groups are
/// never two digits long, so a date cannot hide part of a number.</item>
/// </list>
/// </summary>
public static partial class AccountNumbers
{
    public const char Bullet = '•';

    /// <summary>The compact mark used when the digits are folded away: "••••1234".</summary>
    public const string Folded = "••••";

    /// <summary>
    /// Every masked digit becomes a bullet and the separators stay: "4111 1111 1111 1234" -> "•••• •••• •••• 1234".
    /// Used by receipts (the intake worker and the Documents module).
    /// </summary>
    public static string? Mask(string? text) => Mask(text, fold: false);

    /// <summary>
    /// The masked part of a run folds into four bullets, so not even its length shows:
    /// "CARD 4111 1111 1111 1234" -> "CARD ••••1234". Used by the ledger (statements, PDF statements, the export).
    /// </summary>
    public static string? MaskFolded(string? text) => Mask(text, fold: true);

    private static string? Mask(string? text, bool fold)
    {
        if (string.IsNullOrEmpty(text)) return text;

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
        return result.ToString();
    }

    /// <summary>Where the run that starts at <paramref name="start"/> ends, and how many digits it holds.</summary>
    private static int RunEnd(string text, int start, out int digits)
    {
        var end = start;
        digits = 0;
        while (end < text.Length)
        {
            var c = text[end];
            if (char.IsAsciiDigit(c))
            {
                digits++;
                end++;
                continue;
            }
            if (!IsJoiner(c) || end + 1 >= text.Length || !char.IsAsciiDigit(text[end + 1])) break;
            if (c == '.' && IsDecimals(text, end + 1)) break;
            // A date after a space starts something new ("Invoice 1234 2026-12-25").
            if (c == ' ' && DateAt(text, end + 1) is not null) break;
            end++;
        }
        return end;
    }

    private static bool IsJoiner(char c) => c is ' ' or '-' or '.' or '/';

    /// <summary>One or two digits that end the run: the cents of an amount.</summary>
    private static bool IsDecimals(string text, int from)
    {
        var n = 0;
        while (from + n < text.Length && char.IsAsciiDigit(text[from + n])) n++;
        if (n is < 1 or > 2) return false;
        var next = from + n;
        return next >= text.Length || !(IsJoiner(text[next]) && next + 1 < text.Length && char.IsAsciiDigit(text[next + 1]));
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

    // yyyy-MM-dd, or MM-dd-yyyy / MM-dd-yy; the same separator twice; not glued to more digits.
    [GeneratedRegex(@"\G(?:(?<y>\d{4})(?<s>[-/.])(?<m>\d{1,2})\k<s>(?<d>\d{1,2})|(?<m>\d{1,2})(?<s>[-/.])(?<d>\d{1,2})\k<s>(?<y>\d{4}|\d{2}))(?!\d)(?![-/.]\d)")]
    private static partial Regex Date();
}
