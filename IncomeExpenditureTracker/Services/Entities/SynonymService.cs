using System;
using System.Collections.Generic;
using System.Linq;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using System.Collections.Concurrent;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Messaging;
using IncomeExpenditureTracker.Services.Database;
using IncomeExpenditureTracker.Services.Helpers;
using Microsoft.Extensions.Logging;

namespace IncomeExpenditureTracker.Services.Entities;

// ------------------------------------------------------------
// SYNONYM SERVICE
// ------------------------------------------------------------
// This service loads column synonyms used by the Excel importer.
//
// Why this exists:
// Different banks export Excel statements with different
// column names.
//
// Example:
//
// SBI:
// "Txn Date", "Description", "Debit", "Credit"
//
// HDFC:
// "Date", "Narration", "Withdrawal", "Deposit"
//
// ICICI:
// "Transaction Date", "Remarks", "Debit", "Credit"
//
// Instead of hardcoding these variations in the importer,
// we store them in the database and load them dynamically.
//
// This allows:
// - Supporting new banks easily
// - Supporting different languages
// - Letting users customize column detection
//
// Example database row:
//
// ColumnType   Synonym
// DATE         TXN DATE
// DESCRIPTION  NARRATION
// DEBIT        WITHDRAWAL
// CREDIT       DEPOSIT
// ------------------------------------------------------------

/// <summary>
/// Thread-safe, self-updating state manager for column synonyms .
/// Implements Immutable Snapshot Swapping, Async Lazy stampede defense, event-driven eviction,
/// and atomic transactional self-learning to eliminate redundant SQLite I/O during concurrent staging .
/// </summary>
public class SynonymService : ISynonymService, IDisposable
{
    private readonly IDatabaseService _database;
    private readonly ILogger<SynonymService> _logger;

    private readonly IApplicationBroker _broker;

    // -------------------------------------------------------------------------
    // ASYNC LAZY STAMPEDE DEFENSE
    // -------------------------------------------------------------------------
    // Stores immutable RAM snapshots keyed by normalized Category ("TRANSACTION" vs "METADATA") .
    // Wrapping the Task in a Lazy ensures that if multiple extraction threads hit an empty cache
    // simultaneously during StageFilesAsync, only 1 thread executes the SQLite query .
    // -------------------------------------------------------------------------
    private readonly ConcurrentDictionary<string, Lazy<Task<IReadOnlyDictionary<string, Synonyms>>>> _categoryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<IEnumerable<Synonyms>>>> _allSynonymsCache = new(StringComparer.OrdinalIgnoreCase);

    public SynonymService(IDatabaseService database, ILogger<SynonymService> logger, IApplicationBroker broker)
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
        _broker.Register<ProfileSwappedMessage>(this, (message) => InvalidateCache(null));
    }

    /// <summary>
    /// Seeds baseline domain enum field types for a specific category without overwriting existing data .
    /// Executes within an exponential backoff retry loop and invalidates the RAM cache upon completion .
    /// </summary>
    public async Task SeedDefaultFieldTypesAsync(IEnumerable<string> standardFieldTypes, string category, IDbConnection? conn = null, IDbTransaction? tx = null)
    {
        var normalizedCategory = category.ToUpperInvariant();

        await ExecuteDbActionAsync(async (connection, transaction, cancelToken) =>
        {
            // 1. Get all distinct field types currently in the DB
            var existingTypesQuery = "SELECT DISTINCT FieldType FROM Synonyms WHERE Category = @Category;";
            var selectCmd = new CommandDefinition(
                existingTypesQuery,
                new { Category = normalizedCategory },
                transaction: transaction,
                cancellationToken: cancelToken);

            var existingTypes = (await connection.QueryAsync<string>(selectCmd))
                                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            // 2. Find which standard types are missing from the DB
            var missingTypes = standardFieldTypes.Where(t => !existingTypes.Contains(t));

            // 3. Insert a default baseline record for each missing field type
            // This ensures the table is populated even without custom synonyms
            var insertQuery = @"
            INSERT INTO Synonyms (FieldType, Synonym, Priority, Category)
            VALUES (@FieldType, @Synonym, @Priority, @Category);";

            foreach (var fieldType in missingTypes)
            {
                var insertCmd = new CommandDefinition(
                    insertQuery,
                    new
                    {
                        FieldType = fieldType.ToUpperInvariant(),
                        Synonym = fieldType, // Self-referencing default
                        Priority = 1,        // Baseline priority
                        Category = normalizedCategory
                    },
                    transaction: transaction,
                    cancellationToken: cancelToken);

                await connection.ExecuteAsync(insertCmd);
            }

            // Evict cached snapshot to ensure subsequent extraction tasks see the new baseline seeds
            InvalidateCache(normalizedCategory);
            return true;
        }, conn, tx, CancellationToken.None);
    }

    // ------------------------------------------------------------
    // GET ALL COLUMN SYNONYMS
    // ------------------------------------------------------------
    // Loads all synonyms from the database.
    //
    // This is used by the FieldMapper during Excel import
    // to automatically detect which columns represent:
    //
    // Date
    // Description
    // Debit
    // Credit
    //
    // Returns:
    // List<Synonyms>
    // ------------------------------------------------------------
    public async Task<IEnumerable<Synonyms>> GetAllSynonyms(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        const string cacheKey = "ALL_SYNONYMS";

        try
        {
            var cachedLazy = _allSynonymsCache.GetOrAdd(cacheKey, _ => new Lazy<Task<IEnumerable<Synonyms>>>(async () =>
            {
                try
                {
                    return await _database.ExecuteWithRetryAsync(async (connection, cancelToken) =>
                    {
                        var cmd = new CommandDefinition(
                            "SELECT * FROM Synonyms",
                            cancellationToken: cancelToken
                        );
                        var synonyms = await connection.QueryAsync<Synonyms>(cmd);
                        return synonyms.ToList();
                    }, ct);
                }
                catch
                {
                    // Fault Eviction
                    _allSynonymsCache.TryRemove(cacheKey, out var _);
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
            _logger.LogError(ex, "Failed to load all synonyms from database.");
            throw;
        }
    }

    public async Task<SynonymsHierarchyDto?> GetByIdAsync(int id, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            const string sql = @"
                SELECT
                    Id AS SynonymsId,
                    Synonym AS SynonymName,
                    FieldType,
                    Category AS CategoryName,
                    Priority
                FROM Synonyms
                WHERE Id = @Id
                LIMIT 1;";

            return await _database.ExecuteWithRetryAsync(async (conn, cancelToken) =>
                await conn.QueryFirstOrDefaultAsync<SynonymsHierarchyDto>(new CommandDefinition(sql, new { Id = id }, cancellationToken: cancelToken)), ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch synonym by ID (Id={Id}).", id);
            throw;
        }
    }

    /// <summary>
    /// Serves category-scoped synonyms from an immutable in-memory RAM snapshot in O(1) time .
    /// Eliminates SQLite disk I/O during high-volume parsing and concurrent workbook staging .
    /// Here Category stands for TRANSACTION/META categorisation of header fields.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, Synonyms>> GetSynonymsByCategory(string category, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var normalizedCategory = category.ToUpperInvariant();

        try
        {
            var lazySnapshot = _categoryCache.GetOrAdd(normalizedCategory, _ => new Lazy<Task<IReadOnlyDictionary<string, Synonyms>>>(async () =>
            {
                try
                {
                    return await LoadSynonymsFromDbAsync(normalizedCategory, ct);
                }
                catch
                {
                    // Fault Eviction
                    _categoryCache.TryRemove(normalizedCategory, out var _);
                    throw;
                }
            }, LazyThreadSafetyMode.ExecutionAndPublication));

            return await lazySnapshot.Value;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retrieve synonym snapshot for category '{Category}'.", normalizedCategory);
            throw;
        }
    }

    /// <summary>
    /// Fetches a single page of Synonyms filtered by search text, Category, and multi-select FieldTypes.
    /// </summary>
    public async Task<PagedResult<SynonymsHierarchyDto>> GetPagedSynonymsAsync(TaxonomyPageRequest request, CancellationToken ct = default)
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
                    conditions.Add(@"(Synonym LIKE @Search ESCAPE '\'
                    OR Category LIKE @Search ESCAPE '\'
                    OR FieldType LIKE @Search ESCAPE '\')");
                    parameters.Add("Search", SqlLikeHelper.ToContainsPattern(req.SearchText));
                }

                if (!string.IsNullOrEmpty(req.PrimaryFilter))
                {
                    conditions.Add("Category = @Category");
                    parameters.Add("Category", req.PrimaryFilter);
                }

                if (req.SelectedFilters is { Count: > 0 })
                {
                    conditions.Add("FieldType IN @FieldTypes");
                    parameters.Add("FieldTypes", req.SelectedFilters);
                }

                var whereClause = conditions.Count > 0
                    ? "WHERE " + string.Join(" AND ", conditions)
                    : string.Empty;

                var pageSql = $@"
                SELECT
                    Id AS SynonymsId,
                    Synonym AS SynonymName,
                    FieldType,
                    Category AS CategoryName,
                    Priority
                FROM Synonyms
                {whereClause}
                ORDER BY Category ASC, Priority DESC, Synonym COLLATE NOCASE ASC
                LIMIT @Limit OFFSET @Offset;";

                var items = (await conn.QueryAsync<SynonymsHierarchyDto>(
                    new CommandDefinition(pageSql, parameters, cancellationToken: cancelToken))).ToList();

                int totalCount;
                if (req.Offset == 0 && items.Count < req.Limit)
                {
                    totalCount = items.Count;
                }
                else
                {
                    var countSql = $"SELECT COUNT(1) FROM Synonyms {whereClause};";
                    totalCount = await conn.ExecuteScalarAsync<int>(
                        new CommandDefinition(countSql, parameters, cancellationToken: cancelToken));
                }

                return new PagedResult<SynonymsHierarchyDto>
                {
                    Items = items,
                    TotalCount = totalCount
                };
            }, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch paged synonyms (Offset={Offset}, Limit={Limit}).", req.Offset, req.Limit);
            throw;
        }
    }

    /// <summary>
    /// Returns distinct Categories and FieldTypes (optionally scoped to one Category)
    /// so cascading Synonym filter dropdowns stay complete under pagination.
    /// </summary>
    public async Task<(IReadOnlyList<string> Categories, IReadOnlyList<string> FieldTypes)> GetSynonymFilterMetadataAsync(
        string? category = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {

            return await _database.ExecuteWithRetryAsync(async (conn, cancelToken) =>
            {
                const string catSql = @"
            SELECT DISTINCT Category
            FROM Synonyms
            WHERE Category IS NOT NULL AND Category != ''
            ORDER BY Category ASC;";

                var categories = (await conn.QueryAsync<string>(
                    new CommandDefinition(catSql, cancellationToken: cancelToken))).ToList();

                var fieldSql = string.IsNullOrWhiteSpace(category)
                    ? "SELECT DISTINCT FieldType FROM Synonyms WHERE FieldType IS NOT NULL AND FieldType != '' ORDER BY FieldType ASC;"
                    : "SELECT DISTINCT FieldType FROM Synonyms WHERE Category = @Category AND FieldType IS NOT NULL AND FieldType != '' ORDER BY FieldType ASC;";

                var fieldTypes = (await conn.QueryAsync<string>(
                    new CommandDefinition(fieldSql, new { Category = category?.Trim() }, cancellationToken: cancelToken))).ToList();

                return ((IReadOnlyList<string>)categories, (IReadOnlyList<string>)fieldTypes);
            }, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch synonym filter metadata.");
            throw;
        }
    }

    /// <summary>
    /// Internal factory method that queries SQLite and builds the deduplicated O(1) lookup dictionary .
    /// </summary>
    private async Task<IReadOnlyDictionary<string, Synonyms>> LoadSynonymsFromDbAsync(string normalizedCategory, CancellationToken ct)
    {
        _logger.LogInformation("Cache miss for category '{Category}'. Querying SQLite to build RAM snapshot...", normalizedCategory);

        return await _database.ExecuteWithRetryAsync(async (connection, cancelToken) =>
        {
            // Ordering by Priority DESC is the mathematical foundation for automatic duplicate conflict resolution
            const string sql = @"
                SELECT Synonym, FieldType, Priority, Category
                FROM Synonyms
                WHERE Category = @Category
                ORDER BY Priority DESC;";

            var cmd = new CommandDefinition(
                sql,
                new { Category = normalizedCategory },
                cancellationToken: cancelToken
            );

            var rows = await connection.QueryAsync<Synonyms>(cmd);

            // Build an O(1) case-insensitive dictionary mapping Normalized Synonym -> Full Entity.
            // GroupBy + First() automatically resolves conflicts by claiming the highest Priority.

            var synonymMap = rows
                .GroupBy(s => Normalize(s.Synonym))
                .ToDictionary(s => s.Key, s => s.First(), StringComparer.OrdinalIgnoreCase);

            _logger.LogDebug("Successfully built in-memory snapshot for '{Category}' containing {Count} mappings.", normalizedCategory, synonymMap.Count);
            return synonymMap.AsReadOnly();
        }, ct);
    }

    /// <summary>
    /// Learns a new mapping by inserting a new record with a strictly higher priority
    /// than any previous mappings for the same raw synonym.
    /// Wrapped in an explicit SQLite transaction to guarantee atomicity and prevent race conditions .
    /// Dispatched onto background threads by StatementManager after user edit confirmation .
    /// </summary>
    public async Task LearnFromCorrectionAsync(string rawSynonym, string fieldType, string category, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var normalizedCategory = category.ToUpperInvariant();
        try
        {
            // Defensive string parsing: Strip namespace prefixes (e.g., "Col:DATE" -> "DATE") safely
            var rawFieldType = fieldType.Contains(':') ? fieldType.Split(':')[1].Trim() : fieldType.Trim();

            // -------------------------------------------------------------------------
            // EXPLICIT ATOMIC TRANSACTION
            // -------------------------------------------------------------------------
            // We lock the read-modify-write priority math inside a single SQLite transaction
            // to guarantee two concurrent learning tasks cannot calculate the same Priority number .
            // -------------------------------------------------------------------------

            await _database.ExecuteInTransactionWithRetryAsync(async (connection, transaction, cancelToken) =>
            {
                const string maxPrioritySql = "SELECT MAX(Priority) FROM Synonyms WHERE Synonym = @Synonym AND FieldType = @FieldType AND Category = @Category;";

                /*
                 * WHY MAX(Priority) + 1 INSTEAD OF 0?
                 * 1. Overrides: This is a user correction, so the synonym might already exist
                 *    with a wrong FieldType. A higher priority ensures this new entry wins.
                 * 2. Audit Trail: By doing an INSERT instead of an UPDATE, we preserve the
                 *    historical record of previous mistakes and corrections.
                 */

                var prioritycmd = new CommandDefinition(
                    maxPrioritySql,
                    new
                    {
                        Synonym = rawSynonym,
                        FieldType = rawFieldType,
                        Category = normalizedCategory
                    },
                    transaction: transaction,
                    cancellationToken: cancelToken
                );

                var currentMaxPriority = await connection.QuerySingleOrDefaultAsync<int?>(prioritycmd);

                int newPriority = (currentMaxPriority ?? 0) + 1;

                var newSynonym = new Synonyms
                {
                    FieldType = rawFieldType,
                    Synonym = rawSynonym,
                    Priority = newPriority,
                    Category = normalizedCategory
                };

                const string insertSql = @"
                    INSERT INTO Synonyms (FieldType, Synonym, Priority, Category)
                    VALUES (@FieldType, @Synonym, @Priority, @Category);";

                var insertcmd = new CommandDefinition(
                    insertSql,
                    newSynonym,
                    transaction: transaction,
                    cancellationToken: cancelToken
                );

                await connection.ExecuteAsync(insertcmd);
            }, ct);

            _logger.LogInformation("Learned new mapping for category '{Category}': '{RawSynonym}' -> '{FieldType}'.", normalizedCategory, rawSynonym, rawFieldType);

            // Evict the RAM snapshot for this category so the next extraction task sees the new mapping
            InvalidateCache(normalizedCategory);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SynonymService] Failed to learn from correction: {ex.Message}");
            _logger.LogError(ex, "Failed to execute atomic self-learning for synonym '{RawSynonym}' in category '{Category}'.", rawSynonym, normalizedCategory);
            throw;
        }
    }

    // ------------------------------------------------------------
    // ADD SYNONYM
    // ------------------------------------------------------------
    public async Task AddSynonymAsync(Synonyms synonym, IDbConnection? conn = null, IDbTransaction? tx = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        try
        {

            const string sql = @"
            INSERT INTO Synonyms (FieldType, Synonym, Priority, Category)
            VALUES (@FieldType, @Synonym, @Priority, @Category);";

            await ExecuteDbActionAsync(async (connection, transaction, cancelToken) =>
            {
                const string maxPrioritySql = "SELECT MAX(Priority) FROM Synonyms WHERE Synonym = @Synonym AND FieldType = @FieldType AND Category = @Category;";

                var prioritycmd = new CommandDefinition(
                    maxPrioritySql,
                    new
                    {
                        synonym.Synonym,
                        synonym.FieldType,
                        synonym.Category
                    },
                    transaction: transaction,
                    cancellationToken: cancelToken
                );

                var currentMaxPriority = await connection.QuerySingleOrDefaultAsync<int?>(prioritycmd);

                int newPriority = (currentMaxPriority ?? 0) + 1;

                synonym.Priority = newPriority;

                var cmd = new CommandDefinition(
                    sql,
                    synonym,
                    transaction: transaction,
                    cancellationToken: cancelToken
                );
                await connection.ExecuteAsync(cmd);
                return true;
            }, conn, tx, ct);

            InvalidateCache(synonym.Category);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to add synonym '{Synonym}' for field '{FieldType}'.", synonym.Synonym, synonym.FieldType);
            throw;
        }
    }

    // ------------------------------------------------------------
    // UPDATE SYNONYM
    // ------------------------------------------------------------
    public async Task UpdateSynonymAsync(Synonyms synonym, IDbConnection? conn = null, IDbTransaction? tx = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            const string sql = @"
            UPDATE Synonyms
            SET FieldType = @FieldType,
                Synonym = @Synonym,
                Priority = @Priority,
                Category = @Category
            WHERE Id = @Id;";

            await ExecuteDbActionAsync(async (connection, transaction, cancelToken) =>
            {
                var cmd = new CommandDefinition(
                    sql,
                    synonym,
                    transaction: transaction,
                    cancellationToken: cancelToken
                );
                await connection.ExecuteAsync(cmd);
                return true;
            }, conn, tx, ct);

            InvalidateCache(synonym.Category);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update synonym '{Synonym}' for field '{FieldType}'.", synonym.Synonym, synonym.FieldType);
            throw;
        }
    }

    // ------------------------------------------------------------
    // DELETE SYNONYM
    // ------------------------------------------------------------
    public async Task DeleteSynonymAsync(int id, IDbConnection? conn = null, IDbTransaction? tx = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            const string sql = "DELETE FROM Synonyms WHERE Id = @Id;";

            await ExecuteDbActionAsync(async (connection, transaction, cancelToken) =>
            {
                var cmd = new CommandDefinition(
                    sql,
                    new { Id = id },
                    transaction: transaction,
                    cancellationToken: cancelToken
                );
                await connection.ExecuteAsync(cmd);
                return true;
            }, conn, tx, ct);

            InvalidateCache(null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete synonym with Id '{Id}'.", id);
            throw;
        }
    }


    // ------------------------------------------------------------
    // HELPERS
    // ------------------------------------------------------------
    private async Task<T> ExecuteDbActionAsync<T>(
        Func<IDbConnection, IDbTransaction?, CancellationToken, Task<T>> action,
        IDbConnection? existingConn,
        IDbTransaction? existingTx,
        CancellationToken ct)
    {
        if (existingConn != null)
        {
            return await action(existingConn, existingTx, ct);
        }

        return await _database.ExecuteWithRetryAsync(async (connection, cancelToken) => await action(connection, null, cancelToken), ct);
    }

    /// <summary>
    /// Removes a targeted category snapshot from RAM, forcing the next read request to rebuild from SQLite.
    /// If category is null, clears the entire dictionary.
    /// </summary>
    private void InvalidateCache(string? category)
    {
        _allSynonymsCache.Clear();

        if (string.IsNullOrWhiteSpace(category))
        {
            _categoryCache.Clear();
            _logger.LogInformation("Evicted all category snapshots from SynonymService RAM cache.");
        }
        else
        {
            var normalized = category.ToUpperInvariant();
            if (_categoryCache.TryRemove(normalized, out _))
            {
                _logger.LogInformation("Evicted RAM cache snapshot for category '{Category}'.", normalized);
            }
        }
    }

    private static string Normalize(string text)
    {
        return text
            .ToUpper()
            .Replace("_", " ")
            .Replace("-", " ")
            .Trim();
    }

    public void Dispose()
    {
        _broker.UnregisterAll(this);
        GC.SuppressFinalize(this);
    }
}