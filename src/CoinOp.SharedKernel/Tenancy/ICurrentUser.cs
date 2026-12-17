namespace CoinOp.SharedKernel.Tenancy;

/// <summary>
/// Who is calling and what they may see. Locally this is a fixed user from config;
/// in SaaS it comes from Entra ID / Auth0 claims. Nothing else reads identity directly.
/// </summary>
public interface ICurrentUser
{
    TenantId TenantId { get; }
    string UserId { get; }
    string DisplayName { get; }
    IReadOnlyList<EntityInfo> Entities { get; }

    bool CanAccess(EntityId entityId) => Entities.Any(e => e.Id == entityId);
}
