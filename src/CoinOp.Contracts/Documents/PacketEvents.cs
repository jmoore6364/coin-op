namespace CoinOp.Contracts.Documents;

/// <summary>
/// Published by the Documents module each time a vendor packet goes out (#28): downloaded as a ZIP by the owner, or handed
/// out as a share link. Nothing is emailed; "sent" means the packet left Inventory. Nothing consumes it yet.
/// </summary>
/// <param name="SendId">This one send.</param>
/// <param name="TemplateId">The packet template it was put together from.</param>
/// <param name="RecipientLabel">Free text the owner gave the template (such as a client's name), if any.</param>
/// <param name="DocumentIds">The documents that went in, in the packet's order. Left-out (deleted or missing) ones are not listed.</param>
/// <param name="Via"><see cref="Download"/> or <see cref="Link"/>.</param>
public sealed record PacketSent(
    Guid SendId,
    string TenantId,
    Guid EntityId,
    Guid TemplateId,
    string TemplateName,
    string? RecipientLabel,
    IReadOnlyList<Guid> DocumentIds,
    string Via,
    DateTimeOffset SentAt)
{
    public const string Download = "Download";
    public const string Link = "Link";
}
