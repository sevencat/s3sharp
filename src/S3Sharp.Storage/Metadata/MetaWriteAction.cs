using Microsoft.Data.Sqlite;

namespace S3Sharp.Storage.Metadata;

/// <summary>The connection, transaction and cancellation token a write action runs against.</summary>
public readonly struct MetaWriteContext
{
    internal MetaWriteContext(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        Connection = connection;
        Transaction = transaction;
        CancellationToken = cancellationToken;
    }

    /// <summary>The writer's connection. Commands must set <c>Transaction</c> to <see cref="Transaction"/>.</summary>
    public SqliteConnection Connection { get; }

    /// <summary>The batch transaction. The writer commits it after every action has run.</summary>
    public SqliteTransaction Transaction { get; }

    /// <summary>Cancelled before the action starts keeps it from running at all.</summary>
    public CancellationToken CancellationToken { get; }
}

/// <summary>A unit of work executed inside a metadata batch transaction.</summary>
/// <remarks>
/// Actions run one at a time on the writer's connection while it holds the write lock. They must
/// only perform SQLite work: awaiting unrelated I/O here would block every other metadata write.
/// </remarks>
public delegate void MetaWriteAction(MetaWriteContext context);
