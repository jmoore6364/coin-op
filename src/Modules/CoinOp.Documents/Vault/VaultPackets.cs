using System.Text;
using System.Text.Json.Serialization;

namespace CoinOp.Documents.Vault;

/// <summary>
/// Vendor packets (#28): a saved, ordered list of one entity's documents that comes out as one ZIP of their current versions.
/// These are the pure rules: what a template may hold, what each listed document's state is when the packet is put together,
/// the warning shown for it, and the file names inside the ZIP.
/// </summary>
public static class VaultPackets
{
    public const int MaxNameLength = 120;
    public const int MaxRecipientLength = 120;
    /// <summary>A packet, not the whole vault.</summary>
    public const int MaxDocuments = 25;
    /// <summary>The longest title part of a file name inside the ZIP, before the number and the extension.</summary>
    public const int MaxEntryTitleLength = 80;

    /// <summary>Problems with the template's own fields, by field; empty when there are none. Whether the ids are the entity's is checked apart.</summary>
    public static Dictionary<string, string[]> CheckTemplate(string? name, string? recipientLabel, IReadOnlyList<Guid>? documentIds)
    {
        var errors = new Dictionary<string, string[]>();
        var trimmed = name?.Trim() ?? "";
        if (trimmed.Length == 0) errors["name"] = ["Give the packet a name."];
        else if (trimmed.Length > MaxNameLength) errors["name"] = [$"Keep the name to {MaxNameLength} characters."];
        if (recipientLabel?.Trim().Length > MaxRecipientLength) errors["recipientLabel"] = [$"Keep the recipient to {MaxRecipientLength} characters."];

        if (documentIds is null || documentIds.Count == 0) errors["documentIds"] = ["Choose at least one document."];
        else if (documentIds.Count > MaxDocuments) errors["documentIds"] = [$"A packet holds at most {MaxDocuments} documents."];
        else if (documentIds.Distinct().Count() != documentIds.Count) errors["documentIds"] = ["A document can be in a packet only once."];
        return errors;
    }

    /// <summary>The recipient as stored: trimmed, and null when left empty.</summary>
    public static string? CleanRecipient(string? recipientLabel) =>
        string.IsNullOrWhiteSpace(recipientLabel) ? null : recipientLabel.Trim();

    /// <summary>
    /// The state of a listed document when the packet is put together. Unknown, another entity's or never uploaded is
    /// <see cref="VaultPacketItemStatus.Missing"/>; deleted is <see cref="VaultPacketItemStatus.Deleted"/> (both left out);
    /// an ID document (#30) is <see cref="VaultPacketItemStatus.IdDocument"/> (left out: ID documents never go in a packet);
    /// past its expiry date is <see cref="VaultPacketItemStatus.Expired"/> (still included).
    /// </summary>
    public static VaultPacketItemStatus StatusOf(VaultDocument? document, Guid entityId, DateOnly today)
    {
        if (document is null || document.EntityId != entityId || document.Versions.Count == 0) return VaultPacketItemStatus.Missing;
        if (document.DeletedAt is not null) return VaultPacketItemStatus.Deleted;
        if (VaultIdDocuments.IsIdDocument(document.Type)) return VaultPacketItemStatus.IdDocument;
        if (document.ExpiresOn is { } expires && expires < today) return VaultPacketItemStatus.Expired;
        return VaultPacketItemStatus.Ready;
    }

    /// <summary>Whether a document in this state goes into the ZIP.</summary>
    public static bool IsIncluded(VaultPacketItemStatus status) => status is VaultPacketItemStatus.Ready or VaultPacketItemStatus.Expired;

    /// <summary>What to tell the owner before the packet goes out, or null when nothing needs saying.</summary>
    public static string? Warning(int position, string? title, VaultPacketItemStatus status, DateOnly? expiresOn) => status switch
    {
        VaultPacketItemStatus.Missing => $"Document {position} is no longer in Inventory. It is left out.",
        VaultPacketItemStatus.Deleted => $"{title} (document {position}) was deleted. It is left out.",
        VaultPacketItemStatus.IdDocument => $"{title} (document {position}) is an ID document. ID documents never go in a packet, so it is left out.",
        VaultPacketItemStatus.Expired => $"{title} (document {position}) expired on {expiresOn:yyyy-MM-dd}. It goes in as it is.",
        _ => null,
    };

    /// <summary>
    /// The file's name inside the ZIP: its place in the packet (01, 02…), the document's title and the file's extension,
    /// so the files sort in the packet's order. Safe on every system: no folders, no reserved characters.
    /// </summary>
    public static string EntryName(int position, int count, string title, string fileName, string contentType)
    {
        var digits = Math.Max(2, count.ToString().Length);
        return $"{position.ToString().PadLeft(digits, '0')} - {SafeName(title, MaxEntryTitleLength, "Document")}{ExtensionOf(fileName, contentType)}";
    }

    /// <summary>The ZIP's own name, from the packet's name.</summary>
    public static string ZipName(string packetName) => SafeName(packetName, MaxNameLength, "Packet") + ".zip";

    /// <summary>The text with characters no file system allows (and control characters) made into spaces, squeezed and trimmed.</summary>
    public static string SafeName(string? text, int maxLength, string fallback)
    {
        var builder = new StringBuilder();
        foreach (var c in text ?? "")
        {
            var bad = char.IsControl(c) || c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*';
            var next = bad || char.IsWhiteSpace(c) ? ' ' : c;
            if (next == ' ' && (builder.Length == 0 || builder[^1] == ' ')) continue;
            builder.Append(next);
        }
        var name = builder.ToString().Trim();
        if (name.Length > maxLength) name = name[..maxLength].TrimEnd();
        // Windows drops trailing dots, which would join the name to its extension.
        name = name.TrimEnd('.', ' ');
        return name.Length == 0 ? fallback : name;
    }

    private static readonly Dictionary<string, string[]> Extensions = new()
    {
        [VaultFiles.Pdf] = [".pdf"],
        [VaultFiles.Png] = [".png"],
        [VaultFiles.Jpeg] = [".jpg", ".jpeg"],
        [VaultFiles.Docx] = [".docx"],
        [VaultFiles.Xlsx] = [".xlsx"],
        [VaultFiles.Pptx] = [".pptx"],
        [VaultFiles.Doc] = [".doc"],
        [VaultFiles.Xls] = [".xls"],
        [VaultFiles.Ppt] = [".ppt"],
    };

    /// <summary>The uploaded file's extension when it fits its checked type, otherwise the type's usual one.</summary>
    private static string ExtensionOf(string fileName, string contentType)
    {
        if (!Extensions.TryGetValue(contentType, out var allowed)) return "";
        var own = Path.GetExtension(fileName).ToLowerInvariant();
        return allowed.Contains(own) ? own : allowed[0];
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<VaultPacketItemStatus>))]
public enum VaultPacketItemStatus
{
    /// <summary>Goes in.</summary>
    Ready,
    /// <summary>Past its expiry date: goes in, with a warning.</summary>
    Expired,
    /// <summary>Deleted from Inventory: left out, with a warning.</summary>
    Deleted,
    /// <summary>Not (or no longer) one of the entity's documents: left out, with a warning.</summary>
    Missing,
    /// <summary>An ID document (#30): never goes in a packet, so it is left out, with a warning.</summary>
    IdDocument,
}
