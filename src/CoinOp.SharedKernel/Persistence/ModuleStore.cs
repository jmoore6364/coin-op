using JasperFx.MultiTenancy;
using Marten;
using Microsoft.Extensions.Configuration;

namespace CoinOp.SharedKernel.Persistence;

public static class ModuleStore
{
    public const string ConnectionName = "coinopdb";

    /// <summary>
    /// Defaults every module store shares: its own schema, and conjoined tenancy so
    /// every document and event carries a tenant id (ready for SaaS on day one).
    /// </summary>
    public static void ApplyDefaults(StoreOptions opts, IConfiguration configuration, string schema)
    {
        var connectionString = configuration.GetConnectionString(ConnectionName)
            ?? throw new InvalidOperationException($"Connection string '{ConnectionName}' is missing.");

        opts.Connection(connectionString);
        opts.DatabaseSchemaName = schema;
        opts.Events.DatabaseSchemaName = schema;
        opts.Events.TenancyStyle = TenancyStyle.Conjoined;
        opts.Policies.AllDocumentsAreMultiTenanted();
    }
}
