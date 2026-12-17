using System;
using Dapper;
using System.Data;
using System.Collections.Generic;
using System.Linq;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using IncomeExpenditureTracker.Models;
using Microsoft.Extensions.Logging;
using IncomeExpenditureTracker.Services.Messaging;
using IncomeExpenditureTracker.Services.Helpers;
using IncomeExpenditureTracker.Services.Database;

namespace IncomeExpenditureTracker.Services.Entities;

// ------------------------------------------------------------
// IMPORT BATCH SERVICE
// ------------------------------------------------------------
// This service is responsible for tracking Excel imports.
//
// Each imported statement file creates one ImportBatch record.
// All transactions imported from that file will reference
// this batch using ImportBatchId.
//
// This allows:
//
// • Grouping transactions by import file
// • Filtering transactions in the UI
// • Deleting a full import if needed
// • Preventing duplicate imports later
//
// Example:
//
// ImportBatches table:
//
// Id | FileName          | Source       | ImportDate
// ------------------------------------------------------
// 1  | sbi_jan.xlsx      | SBI Savings  | 2026-03-08
//
// Transactions:
//
// Id | Date | Description | Debit | ImportBatchId
// ------------------------------------------------------
// 1  | ...  | AMAZON      | 500   | 1
// 2  | ...  | SWIGGY      | 300   | 1
// ------------------------------------------------------------
public class ImportBatchService : IImportBatchService, IDisposable
{
    private readonly IDatabaseService _database;
    private readonly ILogger<ImportBatchService> _logger;
    private readonly IApplicationBroker _broker;

    private readonly ConcurrentDictionary<string, Lazy<Task<List<ImportBatch>>>> _importBatchCache = new(StringComparer.OrdinalIgnoreCase);

    public ImportBatchService(IDatabaseService database, ILogger<ImportBatchService> logger, IApplicationBroker broker)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _broker = broker ?? throw new ArgumentNullException(nameof(broker));

        // -------------------------------------------------------------------------
        // ARCHITECTURAL GUARDRAIL: CACHE ANNIHILATION
        // -------------------------------------------------------------------------
        // When the database swaps, we MUST wipe the ConcurrentDictionary
        // to prevent Profile A's data from appearing in Profile B's UI.
        // -------------------------------------------------------------------------
        _broker.Register<ProfileSwappedMessage>(this, (message) => InvalidateCache());
    }

    // ------------------------------------------------------------
    // CREATE IMPORT BATCH
    // ------------------------------------------------------------
    // Creates a new ImportBatch record when a user imports
    // an Excel statement.
    //
    // Parameters:
    // fileName → Name of imported Excel file
    // source   → Bank / account name
    //
    // Returns:
    // ImportBatchId (primary key)
    // ------------------------------------------------------------
    public async Task<int> CreateBatch(
        string fileName,
        string source,
        int? accountId = null,
        IDbConnection? conn = null,
        IDbTransaction? tx = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(fileName))
            throw new ArgumentException("File name cannot be empty.", nameof(fileName));
        try
        {
            return await ExecuteDbActionAsync(async (connection, transaction, cancelToken) =>
            {
                // SQL query inserts a new batch record and returns the generated ID[cite: 2].
                // Included AccountId to match the DatabaseInitializer relational schema[cite: 2].
                const string sql = @"
                    INSERT INTO ImportBatches (FileName, Source, ImportDate, AccountId)
                    VALUES (@FileName, @Source, @ImportDate, @AccountId);

                    SELECT last_insert_rowid();";

                var cmd = new CommandDefinition(
                    sql,
                    new
                    {
                        FileName = fileName,
                        Source = source,
                        ImportDate = DateTime.UtcNow,
                        AccountId = accountId
                    },
                    transaction: transaction,
                    cancellationToken: ct
                );

                // Executed as <long> to prevent Dapper InvalidCastExceptions with SQLite 64-bit rowids
                var batchId = await connection.ExecuteScalarAsync<int>(cmd);

                _logger.LogInformation("Created new ImportBatch ID {BatchId} for file '{FileName}' (Source: '{Source}').", batchId, fileName, source);

                InvalidateCache();
                return batchId;
            }, conn, tx, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // ------------------------------------------------------------
            // ERROR HANDLING
            // ------------------------------------------------------------
            // If batch creation fails, the import process should stop
            // because transactions would not have a valid ImportBatchId.
            //
            // We log the error and rethrow it so the calling service
            // (StatementImportService) can handle it.
            // ------------------------------------------------------------
            _logger.LogError(ex, "Failed to create import batch record for file '{FileName}'.", fileName);
            throw;
        }
    }

    /// <summary>
    /// Deletes an import batch record by its ID. This method is intended for use in scenarios where
    /// an import batch needs to be removed, such as when rolling back an import operation.
    public async Task DeleteBatchAsync(int batchId, IDbConnection? conn = null, IDbTransaction? tx = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            await ExecuteDbActionAsync(async (connection, transaction, cancelToken) =>
            {
                const string sql = "DELETE FROM ImportBatches WHERE Id = @BatchId;";
                var cmd = new CommandDefinition(
                    sql,
                    new { BatchId = batchId },
                    transaction: transaction,
                    cancellationToken: cancelToken
                );
                int rowsAffected = await connection.ExecuteAsync(cmd);

                if (rowsAffected == 0)
                {
                    _logger.LogWarning("No ImportBatch found with ID {BatchId} to delete.", batchId);
                }
                else
                {
                    _logger.LogInformation("Deleted ImportBatch with ID {BatchId}.", batchId);
                }
            }, conn, tx, ct);

            InvalidateCache();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete import batch record with ID {BatchId}.", batchId);
            throw;
        }
    }

    public async Task<List<ImportBatch>> GetAllImportBatches(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var cacheKey = "GET_ALL_IMPORT_BATCHES";
        try
        {
            var cachedLazy = _importBatchCache.GetOrAdd(cacheKey, _ => new Lazy<Task<List<ImportBatch>>>(async () =>
            {
                try
                {
                    // Execute using the standard retry wrapper (no external conn/tx needed)
                    return await _database.ExecuteWithRetryAsync(async (c, cancelToken) =>
                    {
                        const string sql = "SELECT * FROM ImportBatches";
                        var cmd = new CommandDefinition(
                            sql,
                            cancellationToken: cancelToken
                        );
                        var entities = await c.QueryAsync<ImportBatch>(cmd);
                        return entities.ToList();
                    }, ct);
                }
                catch
                {
                    // Fault Eviction: Remove the broken task from cache if the DB fails
                    _importBatchCache.TryRemove(cacheKey, out var _);
                    throw;
                }
            }, LazyThreadSafetyMode.ExecutionAndPublication));

            return await cachedLazy.Value;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve import batch records.");

            throw;
        }
    }

    /// <summary>
    /// Fetches a single page of ImportBatches ordered newest-first, with optional search on FileName or Source.
    /// </summary>
    public async Task<PagedResult<ImportBatch>> GetPagedImportBatchesAsync(TaxonomyPageRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var req = (request ?? new TaxonomyPageRequest()).Normalize();

        try
        {
            return await _database.ExecuteWithRetryAsync(async (conn, cancelToken) =>
            {
                var conditions = new List<string>();
                var parameters = new DynamicParameters();
                parameters.Add("Limit", req.Limit);
                parameters.Add("Offset", req.Offset);

                if (!string.IsNullOrEmpty(req.SearchText))
                {
                    conditions.Add("(FileName LIKE @Search ESCAPE '\\' OR Source LIKE @Search ESCAPE '\\')");
                    parameters.Add("Search", SqlLikeHelper.ToContainsPattern(req.SearchText));
                }

                var whereClause = conditions.Count > 0
                    ? "WHERE " + string.Join(" AND ", conditions)
                    : string.Empty;

                var pageSql = $@"
                SELECT Id, FileName, Source, ImportDate, AccountId
                FROM ImportBatches
                {whereClause}
                ORDER BY ImportDate DESC, Id DESC
                LIMIT @Limit OFFSET @Offset;";

                var items = (await conn.QueryAsync<ImportBatch>(
                    new CommandDefinition(pageSql, parameters, cancellationToken: cancelToken))).ToList();

                int totalCount;
                if (req.Offset == 0 && items.Count < req.Limit)
                {
                    totalCount = items.Count;
                }
                else
                {
                    var countSql = $"SELECT COUNT(1) FROM ImportBatches {whereClause};";
                    totalCount = await conn.ExecuteScalarAsync<int>(
                        new CommandDefinition(countSql, parameters, cancellationToken: cancelToken));
                }

                return new PagedResult<ImportBatch>
                {
                    Items = items,
                    TotalCount = totalCount
                };
            }, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch paged import batches (Offset={Offset}, Limit={Limit}).", req.Offset, req.Limit);
            throw;
        }
    }

    public async Task<int> GetIdByFileName(string filename, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            return await _database.ExecuteWithRetryAsync(async (c, cancelToken) =>
                    {
                        const string sql = "SELECT 1 FROM ImportBatches WHERE FileName = @FileName LIMIT 1";
                        var cmd = new CommandDefinition(
                            sql,
                            new { FileName = filename },
                            cancellationToken: cancelToken
                        );
                        var Id = await c.ExecuteScalarAsync<int>(cmd);
                        return Id;
                    }, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve import batch ID for Filename {filename}.", filename);

            throw;
        }
    }

    private void InvalidateCache()
    {
        _importBatchCache.Clear();
        _logger.LogInformation("Evicted ImportBatchService RAM cache due to data mutation.");
    }

    // =========================================================================
    // EXECUTION WRAPPERS
    // =========================================================================

    /// <summary>
    /// Overload for operations that do NOT return a result (e.g., DELETE, UPDATE).
    /// Routes queries through the resilient ExecuteWithRetryAsync wrapper unless an active
    /// connection and transaction are passed from a parent orchestrator.
    /// </summary>
    private async Task ExecuteDbActionAsync(
        Func<IDbConnection, IDbTransaction?, CancellationToken, Task> action,
        IDbConnection? existingConn,
        IDbTransaction? existingTx,
        CancellationToken ct)
    {
        if (existingConn != null)
        {
            // Execute directly within the parent transaction boundary
            await action(existingConn, existingTx, ct);
            return;
        }

        // Execute as a standalone, retry-protected UI operation
        await _database.ExecuteWithRetryAsync(async (connection, cancelToken) => await action(connection, null, cancelToken), ct);
    }

    /// <summary>
    /// Overload for operations that DO return a result (e.g., SELECT).
    /// Routes queries through the resilient ExecuteWithRetryAsync wrapper unless an active
    /// connection and transaction are passed from a parent orchestrator.
    /// </summary>
    private async Task<T> ExecuteDbActionAsync<T>(
        Func<IDbConnection, IDbTransaction?, CancellationToken, Task<T>> action,
        IDbConnection? existingConn,
        IDbTransaction? existingTx,
        CancellationToken ct)
    {
        if (existingConn != null)
        {
            // Execute directly within the parent transaction boundary (e.g., StatementImportService)[cite: 1]
            return await action(existingConn, existingTx, ct);
        }

        // Execute as a standalone, retry-protected UI operation[cite: 1]
        return await _database.ExecuteWithRetryAsync(async (connection, cancelToken) => await action(connection, null, cancelToken), ct);
    }

    public void Dispose()
    {
        _broker.UnregisterAll(this);
        GC.SuppressFinalize(this);
    }
}