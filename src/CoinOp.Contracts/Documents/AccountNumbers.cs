using System.Text;

namespace CoinOp.Contracts.Documents;

/// <summary>
/// Only the last four digits of an account or card number are ever stored or shown. Text read from a receipt goes
/// through <see cref="Mask"/> before it is stored, logged or sent anywhere: in any run of more than four digits
/// (digits may be split by single spaces or dashes, as card numbers are printed) every digit but the last four
/// becomes a bullet. Shared by the intake worker and the API, so both sides apply the same rule.
/// </summary>
public static class AccountNumbers
{
    public const char Bullet = '•';

    public static string? Mask(string? text)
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

            // A run: digits, possibly joined by one space or dash between digits.
            var end = i;
            var digits = 0;
            while (end < text.Length)
            {
                if (char.IsAsciiDigit(text[end]))
                {
                    digits++;
                    end++;
                }
                else if (text[end] is ' ' or '-' && end + 1 < text.Length && char.IsAsciiDigit(text[end + 1]))
                {
                    end++;
                }
                else break;
            }

            var keep = digits > 4 ? 4 : digits;
            var seen = 0;
            for (var j = i; j < end; j++)
            {
                var c = text[j];
                if (char.IsAsciiDigit(c))
                {
                    seen++;
                    result.Append(seen > digits - keep ? c : Bullet);
                }
                else result.Append(c);
            }
            i = end;
        }
        return result.ToString();
    }
}
