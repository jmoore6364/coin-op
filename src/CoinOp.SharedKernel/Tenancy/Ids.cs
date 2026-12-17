namespace CoinOp.SharedKernel.Tenancy;

/// <summary>The account (SaaS customer). Local mode has exactly one.</summary>
public readonly record struct TenantId(string Value)
{
    public override string ToString() => Value;
}

/// <summary>
/// A set of books inside a tenant: a business (an LLC) or Personal.
/// Shown in the UI as "Player select". Money never mixes between entities
/// except through an explicit transfer.
/// </summary>
public readonly record struct EntityId(Guid Value)
{
    public override string ToString() => Value.ToString();
}

public enum EntityKind
{
    Business,
    Personal,
}

public sealed record EntityInfo(EntityId Id, string Name, EntityKind Kind, string PlayerLabel);
