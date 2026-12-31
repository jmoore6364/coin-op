using Marten;
using Marten.Services;
using Npgsql;

namespace CoinOp.Api.IntegrationTests;

/// <summary>Keeps the text of every SQL statement a store's sessions send.</summary>
internal sealed class SqlCapture : IMartenLogger, IMartenSessionLogger
{
    private readonly List<string> _statements = [];

    public IReadOnlyList<string> Statements
    {
        get { lock (_statements) return _statements.ToList(); }
    }

    private void Add(string sql)
    {
        lock (_statements) _statements.Add(sql);
    }

    public IMartenSessionLogger StartSession(IQuerySession session) => this;
    public void SchemaChange(string sql) => Add(sql);
    public void LogSuccess(NpgsqlCommand command) => Add(command.CommandText);
    public void LogFailure(NpgsqlCommand command, Exception ex) => Add(command.CommandText);
    public void LogSuccess(NpgsqlBatch batch)
    {
        foreach (var c in batch.BatchCommands) Add(c.CommandText);
    }
    public void LogFailure(NpgsqlBatch batch, Exception ex)
    {
        foreach (var c in batch.BatchCommands) Add(c.CommandText);
    }
    public void LogFailure(Exception ex, string message)
    {
    }
    public void RecordSavedChanges(IDocumentSession session, IChangeSet commit)
    {
    }
    public void OnBeforeExecute(NpgsqlCommand command)
    {
    }
    public void OnBeforeExecute(NpgsqlBatch batch)
    {
    }
}
