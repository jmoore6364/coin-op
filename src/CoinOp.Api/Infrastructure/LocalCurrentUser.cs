using CoinOp.SharedKernel.Tenancy;
using Microsoft.Extensions.Options;

namespace CoinOp.Api.Infrastructure;

/// <summary>Local mode: one fixed user from configuration. Replaced by a claims-based user in SaaS.</summary>
public sealed class LocalCurrentUser(IOptions<LocalUserOptions> options) : ICurrentUser
{
    private readonly LocalUserOptions _options = options.Value;

    public TenantId TenantId => new(_options.TenantId);
    public string UserId => _options.UserId;
    public string DisplayName => _options.DisplayName;

    public IReadOnlyList<EntityInfo> Entities => _options.Entities
        .Select(e => new EntityInfo(new EntityId(e.Id), e.Name, e.Kind, e.PlayerLabel))
        .ToList();
}

public sealed class LocalUserOptions
{
    public const string Section = "CoinOp:LocalUser";

    public string TenantId { get; set; } = "local";
    public string UserId { get; set; } = "owner";
    public string DisplayName { get; set; } = "Player";
    public List<LocalEntity> Entities { get; set; } = [];
}

public sealed class LocalEntity
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public EntityKind Kind { get; set; }
    public string PlayerLabel { get; set; } = "";
}
