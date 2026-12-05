using Microsoft.Data.Sqlite;

namespace S3Sharp.Storage.Metadata;

/// <summary>
/// One group-commit unit: every item runs inside one transaction and commits together.
/// </summary>
internal sealed class MetaBatch
{
    // Reused for each item: a savepoint is released or rolled back before the next one starts.
    private const string SavepointName = "s3sharp_item";

    private readonly List<MetaWriteItem> _items;

    public MetaBatch(List<MetaWriteItem> items) => _items = items;

    /// <summary>Executes every item and commits once.</summary>
    /// <returns><see langword="true"/> when the transaction committed.</returns>
    public bool Execute(MetadataDatabase database)
    {
        SqliteConnection? connection = null;
        SqliteTransaction? transaction = null;
        try
        {
            connection = database.OpenConnection();
            transaction = connection.BeginTransaction(deferred: false);

            foreach (var item in _items)
            {
                ExecuteItem(connection, transaction, item);
            }

            transaction.Commit();
        }
        catch (Exception exception)
        {
            // The transaction is unusable; whatever the actions wrote is rolled back.
            try
            {
                transaction?.Rollback();
            }
            catch (Exception)
            {
                // Already rolled back or the connection is gone; there is nothing left to undo.
            }

            foreach (var item in _items)
            {
                item.MarkBatchFailed(exception);
                item.Complete();
            }

            return false;
        }
        finally
        {
            try
            {
                transaction?.Dispose();
            }
            catch (Exception)
            {
                // Disposal failures must not strand the items that were just resolved.
            }

            try
            {
                connection?.Dispose();
            }
            catch (Exception)
            {
                // Same as above.
            }
        }

        foreach (var item in _items)
        {
            item.Complete();
        }

        return true;
    }

    private static void ExecuteItem(
        SqliteConnection connection,
        SqliteTransaction transaction,
        MetaWriteItem item)
    {
        if (item.CancellationToken.IsCancellationRequested)
        {
            item.MarkCanceled();
            return;
        }

        // A savepoint keeps one item's partial writes out of the batch when its action fails.
        transaction.Save(SavepointName);
        try
        {
            item.Action(new MetaWriteContext(connection, transaction, item.CancellationToken));
        }
        catch (OperationCanceledException) when (item.CancellationToken.IsCancellationRequested)
        {
            RollbackToSavepoint(transaction);
            item.MarkCanceled();
            return;
        }
        catch (Exception exception)
        {
            RollbackToSavepoint(transaction);
            item.MarkFailed(exception);
            return;
        }

        transaction.Release(SavepointName);
        item.MarkSucceeded();
    }

    private static void RollbackToSavepoint(SqliteTransaction transaction)
    {
        transaction.Rollback(SavepointName);
        transaction.Release(SavepointName);
    }
}
