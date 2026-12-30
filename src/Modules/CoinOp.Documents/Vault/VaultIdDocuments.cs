using System.Text.RegularExpressions;

namespace CoinOp.Documents.Vault;

/// <summary>
/// Personal ID documents (#30): passports, driver's licenses, state IDs and other government IDs. Coin-Op keeps only the
/// encrypted file, its type, a title, an optional holder label (such as "Owner") and the expiry date. The ID number is never
/// asked for, read from the file or stored, so there is no field for it anywhere; these rules also keep it out of the title,
/// the holder label and the stored file name. ID documents cannot be power-ups or go in vendor packets, and a share link for one
/// needs an explicit yes and lasts at most <see cref="MaxLinkHours"/> hours.
/// </summary>
public static partial class VaultIdDocuments
{
    /// <summary>A share link of an ID document lasts this long at most (and by default).</summary>
    public const int MaxLinkHours = 24;

    public const int MaxHolderLength = 60;

    public const string NumberInTitle = "Leave the ID number out of the title. Coin-Op keeps only the file and its expiry date, never the number.";
    public const string NumberInHolder = "Leave the ID number out of the holder. A name or a word like Owner is enough.";

    /// <summary>Whether documents of this type are personal ID documents.</summary>
    public static bool IsIdDocument(VaultDocumentType type) => type is
        VaultDocumentType.Passport or VaultDocumentType.DriversLicense or VaultDocumentType.StateId or VaultDocumentType.GovernmentId;

    /// <summary>
    /// Whether the text looks like it holds an ID number: a run of 6 or more digits (spaces, dots or dashes between them count
    /// as one run, so "123 45 6789" does), or one to three letters right before 5 or more digits, as in many license and
    /// passport numbers ("D1234567", "X-12345"). Dates (2027-06-30, 6/30/2027, 30.06.2027) are left out first: a title
    /// may say when the document runs out.
    /// </summary>
    public static bool LooksLikeIdNumber(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var withoutDates = DatePattern().Replace(text, " ");
        return DigitRun().IsMatch(withoutDates) || LetteredNumber().IsMatch(withoutDates);
    }

    /// <summary>The title for an ID document given none, when its file's name looks like it holds the number: the type's name.</summary>
    public static string DefaultTitle(VaultDocumentType type) => type switch
    {
        VaultDocumentType.Passport => "Passport",
        VaultDocumentType.DriversLicense => "Driver's license",
        VaultDocumentType.StateId => "State ID",
        _ => "Government ID",
    };

    /// <summary>
    /// The file name to keep for an ID document: the uploaded one, unless it looks like it holds the number; then the type's
    /// name with the file's extension (the real name is shown in the version list, so it must not carry the number).
    /// </summary>
    public static string SafeFileName(VaultDocumentType type, string fileName)
    {
        if (!LooksLikeIdNumber(Path.GetFileNameWithoutExtension(fileName))) return fileName;
        var stem = DefaultTitle(type).Replace("'", "").Replace(' ', '-').ToLowerInvariant();
        return stem + Path.GetExtension(fileName).ToLowerInvariant();
    }

    /// <summary>The holder as stored: trimmed, and null when left empty.</summary>
    public static string? CleanHolder(string? holder) => string.IsNullOrWhiteSpace(holder) ? null : holder.Trim();

    /// <summary>
    /// Problems with an upload's title and holder, by field. For an ID document the title and holder must not look like they hold
    /// the number; other documents have no holder.
    /// </summary>
    public static Dictionary<string, string[]> CheckLabels(VaultDocumentType type, string? title, string? holder)
    {
        var errors = new Dictionary<string, string[]>();
        var cleanHolder = CleanHolder(holder);
        if (!IsIdDocument(type))
        {
            if (cleanHolder is not null) errors["holderLabel"] = ["A holder is only for ID documents (passport, driver's license, state ID)."];
            return errors;
        }
        if (LooksLikeIdNumber(title)) errors["title"] = [NumberInTitle];
        if (cleanHolder?.Length > MaxHolderLength) errors["holderLabel"] = [$"Keep the holder to {MaxHolderLength} characters."];
        else if (LooksLikeIdNumber(cleanHolder)) errors["holderLabel"] = [NumberInHolder];
        return errors;
    }

    [GeneratedRegex(@"\b(?:\d{4}[-./]\d{1,2}[-./]\d{1,2}|\d{1,2}[-./]\d{1,2}[-./]\d{2,4})\b")]
    private static partial Regex DatePattern();

    [GeneratedRegex(@"\d(?:[\s.\-]?\d){5,}")]
    private static partial Regex DigitRun();

    [GeneratedRegex(@"(?<![A-Za-z])[A-Za-z]{1,3}[\s\-]?\d{5,}", RegexOptions.CultureInvariant)]
    private static partial Regex LetteredNumber();
}
