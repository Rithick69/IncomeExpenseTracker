using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Database;
using IncomeExpenditureTracker.Services.Entities;
using IncomeExpenditureTracker.Services.Messaging;
using IncomeExpenditureTracker.Tests.Fixtures;

namespace IncomeExpenditureTracker.Tests.Integration;

public class TransactionServiceTests : IAsyncLifetime
{
    private readonly DatabaseTestFixture _fixture = new();
    private Mock<IDatabaseService> _dbMock = null!;
    private Mock<IApplicationBroker> _brokerMock = null!;
    private Action<ProfileSwappedMessage>? _profileSwappedHandler;
    private TransactionService _service = null!;

    private int _accountAId;
    private int _accountBId;
    private int _transferTagId;
    private int _foodTagId;
    private int _batch1Id;
    private int _batch2Id;

    private int _dbReadCount;
    private TaskCompletionSource<bool>? _readGate;
    private TaskCompletionSource<bool>? _readEnteredSignal;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();

        _dbMock = CreateSqliteBackedDatabaseMock(_fixture.ConnectionString);
        _brokerMock = new Mock<IApplicationBroker>();
        _brokerMock
            .Setup(b => b.Register(It.IsAny<object>(), It.IsAny<Action<ProfileSwappedMessage>>()))
            .Callback<object, Action<ProfileSwappedMessage>>((_, handler) => _profileSwappedHandler = handler);

        var initializer = new DatabaseInitializer(
            _dbMock.Object,
            Mock.Of<ISynonymService>(),
            NullLogger<DatabaseInitializer>.Instance);

        await initializer.InitializeAsync();

        // Wipe any #if DEBUG seed rows so assertions are deterministic in both Debug and Release builds.
        await using var conn = await OpenConnectionAsync();
        await conn.ExecuteAsync("DELETE FROM Transactions;");

        var entityId = await conn.ExecuteScalarAsync<int>(
            "INSERT INTO Entities (Name, Country) VALUES ('Test Bank', 'IN'); SELECT last_insert_rowid();");

        _accountAId = await conn.ExecuteScalarAsync<int>(@"
            INSERT INTO Accounts (AccountNumber, EntityId, EntityName, AccountType, Currency)
            VALUES ('11110001', @EntityId, 'HDFC', 'Savings', 'INR');
            SELECT last_insert_rowid();", new { EntityId = entityId });

        _accountBId = await conn.ExecuteScalarAsync<int>(@"
            INSERT INTO Accounts (AccountNumber, EntityId, EntityName, AccountType, Currency)
            VALUES ('22220002', @EntityId, 'SBI', 'Savings', 'INR');
            SELECT last_insert_rowid();", new { EntityId = entityId });

        _transferTagId = await conn.ExecuteScalarAsync<int>(
            "INSERT INTO Tags (Name) VALUES ('Transfer'); SELECT last_insert_rowid();");

        _foodTagId = await conn.ExecuteScalarAsync<int>(
            "INSERT INTO Tags (Name) VALUES ('Food'); SELECT last_insert_rowid();");

        _batch1Id = await conn.ExecuteScalarAsync<int>(@"
            INSERT INTO ImportBatches (FileName, Source, AccountId)
            VALUES ('batch1.xlsx', 'Excel', @AccountId);
            SELECT last_insert_rowid();", new { AccountId = _accountAId });

        _batch2Id = await conn.ExecuteScalarAsync<int>(@"
            INSERT INTO ImportBatches (FileName, Source, AccountId)
            VALUES ('batch2.xlsx', 'Excel', @AccountId);
            SELECT last_insert_rowid();", new { AccountId = _accountBId });

        _service = new TransactionService(
            _dbMock.Object,
            NullLogger<TransactionService>.Instance,
            _brokerMock.Object);
    }

    public async Task DisposeAsync()
    {
        _service.Dispose();
        await _fixture.DisposeAsync();
    }

    // =========================================================================
    // 1. OPTION B: PERSISTED TRANSFER LINK / UNLINK, MIGRATION & BALANCE SAFETY
    // =========================================================================

    [Fact]
    public async Task LinkAndUnlinkTransfer_PersistsTransferParent_AndPreservesRealLegsOnUnlink()
    {
        int debitId = await SeedTransactionAsync(_accountAId, debit: 500m, credit: 0m, batchId: _batch1Id, reviewStatus: ReviewFlags.MissingTag);
        int creditId = await SeedTransactionAsync(_accountBId, debit: 0m, credit: 500m, batchId: _batch2Id, reviewStatus: ReviewFlags.MissingTag);

        await _service.LinkTransferAsync(debitId, creditId, _transferTagId, memo: "Monthly move");

        var rootRows = await _service.GetFilteredTransactionsAsync(new TransactionFilterArgs(TypeFilter: TransactionTypeFilter.TransfersOnly));
        var parent = Assert.Single(rootRows);
        Assert.Null(parent.AccountId);
        Assert.Null(parent.ImportBatchId);
        Assert.True(parent.ReviewStatus.HasFlag(ReviewFlags.IsTransferParent));
        Assert.Equal("Monthly move", parent.Memo);
        Assert.Contains("HDFC", parent.Source);
        Assert.Contains("SBI", parent.Source);

        // Pre-ordered Debit first, Credit second
        var children = await _service.GetChildrenByParentIdsAsync(new[] { parent.Id });
        Assert.Equal(2, children.Count);
        Assert.Equal(debitId, children[0].Id);
        Assert.Equal(creditId, children[1].Id);
        Assert.All(children, c =>
        {
            Assert.Equal(parent.Id, c.ParentTransactionId);
            Assert.Equal(_transferTagId, c.TagId);
            Assert.False(c.ReviewStatus.HasFlag(ReviewFlags.MissingTag));
        });

        // No double-counting in balances
        Assert.Equal(0m, await _service.GetTotalGlobalBalanceAsync());
        Assert.Equal(-500m, await _service.GetAccountsBalanceSumAsync(new[] { _accountAId }));
        Assert.Equal(500m, await _service.GetAccountsBalanceSumAsync(new[] { _accountBId }));

        // Unlink via child leg ID: must detach legs BEFORE deleting parent so ON DELETE CASCADE preserves both legs
        await _service.UnlinkTransferAsync(creditId);

        var afterUnlink = await _service.GetTransactionsByIdsAsync(new[] { parent.Id, debitId, creditId });
        Assert.Equal(2, afterUnlink.Count);
        Assert.DoesNotContain(afterUnlink, t => t.Id == parent.Id);
        Assert.All(afterUnlink, leg => Assert.Null(leg.ParentTransactionId));
    }

    [Fact]
    public async Task LinkTransferAsync_RepeatedSamePairIsIdempotent_ThirdLegConflictThrows()
    {
        int debitId = await SeedTransactionAsync(_accountAId, debit: 500m, credit: 0m);
        int creditId = await SeedTransactionAsync(_accountBId, debit: 0m, credit: 500m);
        int otherCreditId = await SeedTransactionAsync(_accountBId, debit: 0m, credit: 500m);

        await _service.LinkTransferAsync(debitId, creditId, _transferTagId);
        await _service.LinkTransferAsync(debitId, creditId, _transferTagId); // Idempotent no-op

        var parents = await _service.GetFilteredTransactionsAsync(new TransactionFilterArgs(TypeFilter: TransactionTypeFilter.TransfersOnly));
        Assert.Single(parents);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.LinkTransferAsync(debitId, otherCreditId, _transferTagId));
    }

    [Fact]
    public async Task UnlinkTransfer_Split_AndRevertSplit_EnforceIdempotencyAndRejectDoubleSplit()
    {
        // 1. UnlinkTransferAsync called twice -> second call is a clean no-op
        int debitId = await SeedTransactionAsync(_accountAId, debit: 500m, credit: 0m);
        int creditId = await SeedTransactionAsync(_accountBId, debit: 0m, credit: 500m);
        await _service.LinkTransferAsync(debitId, creditId, _transferTagId);

        await _service.UnlinkTransferAsync(debitId);
        await _service.UnlinkTransferAsync(debitId); // Idempotent no-op

        var legsAfterDoubleUnlink = await _service.GetTransactionsByIdsAsync(new[] { debitId, creditId });
        Assert.Equal(2, legsAfterDoubleUnlink.Count);
        Assert.All(legsAfterDoubleUnlink, l => Assert.Null(l.ParentTransactionId));

        // 2. SplitTransactionAsync called twice on the same parent -> second call throws without creating duplicate children
        int parentId = await SeedTransactionAsync(_accountAId, debit: 100m, credit: 0m);
        List<Transaction> BuildSplitLines() => new()
    {
        new() { Description = "Line 1", Debit = 60m, Credit = 0m, TagId = _foodTagId, RawAmountText = "Dr: 60.00" },
        new() { Description = "Line 2", Debit = 40m, Credit = 0m, TagId = _foodTagId, RawAmountText = "Dr: 40.00" }
    };

        await _service.SplitTransactionAsync(parentId, BuildSplitLines());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.SplitTransactionAsync(parentId, BuildSplitLines()));

        var children = await _service.GetChildrenByParentIdsAsync(new[] { parentId });
        Assert.Equal(2, children.Count);

        // 3. RevertSplitAsync called twice -> second call is a clean no-op
        await _service.RevertSplitAsync(parentId);
        await _service.RevertSplitAsync(parentId);

        Assert.Empty(await _service.GetChildrenByParentIdsAsync(new[] { parentId }));
        var restoredParent = Assert.Single(await _service.GetTransactionsByIdsAsync(new[] { parentId }));
        Assert.False(restoredParent.ReviewStatus.HasFlag(ReviewFlags.IsSplitParent));
    }

    [Fact]
    public async Task DeleteByBatchIdAsync_PartialTransferBatch_DetachesSurvivingLegAndDeletesOrphanParent()
    {
        int debitId = await SeedTransactionAsync(_accountAId, debit: 1200m, credit: 0m, batchId: _batch1Id);
        int creditId = await SeedTransactionAsync(_accountBId, debit: 0m, credit: 1200m, batchId: _batch2Id);
        await _service.LinkTransferAsync(debitId, creditId, _transferTagId);

        await _service.DeleteByBatchIdAsync(_batch1Id);

        await using var conn = await OpenConnectionAsync();
        var remaining = (await conn.QueryAsync<Transaction>("SELECT * FROM Transactions;")).ToList();

        var survivor = Assert.Single(remaining);
        Assert.Equal(creditId, survivor.Id);
        Assert.Null(survivor.ParentTransactionId);
        Assert.Equal(1200m, await _service.GetTotalGlobalBalanceAsync());
    }

    [Fact]
    public async Task DatabaseInitializer_V1ToV2Migration_ConvertsLegacyLinkedPairsWithoutBalanceDrift()
    {
        int debitId = await SeedTransactionAsync(_accountAId, debit: 750.25m, credit: 0m, batchId: _batch1Id);
        int creditId = await SeedTransactionAsync(_accountBId, debit: 0m, credit: 750.25m, batchId: _batch2Id);

        await using (var conn = await OpenConnectionAsync())
        {
            await conn.ExecuteAsync("UPDATE Transactions SET LinkedTransactionId = @C WHERE Id = @D;", new { C = creditId, D = debitId });
            await conn.ExecuteAsync("UPDATE Transactions SET LinkedTransactionId = @D WHERE Id = @C;", new { D = debitId, C = creditId });
            await conn.ExecuteAsync("PRAGMA user_version = 1;");
        }

        decimal balanceBefore = await _service.GetTotalGlobalBalanceAsync();

        var initializer = new DatabaseInitializer(
            _dbMock.Object,
            Mock.Of<ISynonymService>(),
            NullLogger<DatabaseInitializer>.Instance);
        await initializer.InitializeAsync();
        _service.InvalidateCache();

        await using (var conn = await OpenConnectionAsync())
        {
            Assert.Equal(2, await conn.ExecuteScalarAsync<int>("PRAGMA user_version;"));
            Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(1) FROM Transactions WHERE LinkedTransactionId IS NOT NULL;"));
        }

        var parents = await _service.GetFilteredTransactionsAsync(new TransactionFilterArgs(TypeFilter: TransactionTypeFilter.TransfersOnly));
        var migratedParent = Assert.Single(parents);
        var legs = await _service.GetChildrenByParentIdsAsync(new[] { migratedParent.Id });
        Assert.Equal(2, legs.Count);
        Assert.Equal(balanceBefore, await _service.GetTotalGlobalBalanceAsync());
    }

    // =========================================================================
    // 2. SERVER-SIDE GUARDS, FLAG RECALCULATION & FILTER QUERIES
    // =========================================================================

    [Fact]
    public async Task UpdateTransactionsBulkAsync_RecalculatesCreditOnlyMissingPayee_AndEnforcesTransferLocks()
    {
        int debitId = await SeedTransactionAsync(_accountAId, debit: 100m, credit: 0m, reviewStatus: ReviewFlags.MissingPayee | ReviewFlags.MissingTag);
        int creditId = await SeedTransactionAsync(_accountBId, debit: 0m, credit: 200m, reviewStatus: ReviewFlags.None);

        await _service.UpdateTransactionsBulkAsync(new[]
        {
            new TransactionCorrectionDTO
            {
                TransactionId = debitId,
                Date = DateTime.Today,
                Debit = 100m,
                Credit = 0m,
                TargetTagId = _foodTagId,
                PayeeId = null
            },
            new TransactionCorrectionDTO
            {
                TransactionId = creditId,
                Date = DateTime.Today,
                Debit = 0m,
                Credit = 200m,
                TargetTagId = _foodTagId,
                PayeeId = null
            }
        });

        var updated = (await _service.GetTransactionsByIdsAsync(new[] { debitId, creditId })).ToDictionary(t => t.Id);
        Assert.False(updated[debitId].ReviewStatus.HasFlag(ReviewFlags.MissingPayee));
        Assert.True(updated[creditId].ReviewStatus.HasFlag(ReviewFlags.MissingPayee));

        int xferDebit = await SeedTransactionAsync(_accountAId, debit: 300m, credit: 0m);
        int xferCredit = await SeedTransactionAsync(_accountBId, debit: 0m, credit: 300m);
        await _service.LinkTransferAsync(xferDebit, xferCredit, _transferTagId);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.UpdateTransactionsBulkAsync(new[]
            {
                new TransactionCorrectionDTO
                {
                    TransactionId = xferDebit,
                    Date = DateTime.Today,
                    Debit = 300m,
                    Credit = 0m,
                    TargetTagId = _foodTagId
                }
            }));
    }

    [Fact]
    public async Task GetFilteredTransactionsAsync_SupportsChildExistsFilters_WildcardEscaping_AndTriageMask()
    {
        int debitId = await SeedTransactionAsync(_accountAId, debit: 400m, credit: 0m, batchId: _batch1Id, source: "50%_OFF_STORE");
        int creditId = await SeedTransactionAsync(_accountBId, debit: 0m, credit: 400m, batchId: _batch2Id, source: "NORMAL_STORE");
        await _service.LinkTransferAsync(debitId, creditId, _transferTagId);

        int plainId = await SeedTransactionAsync(_accountAId, debit: 50m, credit: 0m, source: "500_OFF_STORE", tagId: _foodTagId);

        // 1. Account filter matches TransferParent via child EXISTS
        var accountFiltered = await _service.GetFilteredTransactionsAsync(new TransactionFilterArgs(AccountIds: new[] { _accountBId }));
        Assert.Single(accountFiltered);
        Assert.True(accountFiltered[0].ReviewStatus.HasFlag(ReviewFlags.IsTransferParent));

        // 2. Literal LIKE wildcard escaping: "50%_OFF" matches "50%_OFF_STORE" child, NOT "500_OFF_STORE"
        var searchFiltered = await _service.GetFilteredTransactionsAsync(new TransactionFilterArgs(SearchText: "50%_OFF"));
        Assert.Single(searchFiltered);
        Assert.NotEqual(plainId, searchFiltered[0].Id);

        // 3. Triage mode (~80) excludes clean TransferParents and clean standard rows
        var triageRows = await _service.GetFilteredTransactionsAsync(new TransactionFilterArgs(IsTriageMode: true));
        Assert.Empty(triageRows);
    }

    // =========================================================================
    // 3. STALE CACHE, PARALLEL STAMPEDE, CANCEL & EXIT (DISPOSE) EDGE CASES
    // =========================================================================

    [Fact]
    public async Task GetFilteredTransactionsAsync_ParallelStampede_QueriesSqliteExactlyOnce()
    {
        await SeedTransactionAsync(_accountAId, debit: 100m, credit: 0m);
        var args = new TransactionFilterArgs(Limit: 50, Offset: 0);

        _dbReadCount = 0;
        _readEnteredSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _readGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, 10)
            .Select(_ => _service.GetFilteredTransactionsAsync(args))
            .ToArray();

        await _readEnteredSignal.Task.WaitAsync(TimeSpan.FromSeconds(2));
        _readGate.SetResult(true);

        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, Volatile.Read(ref _dbReadCount));
        Assert.All(results, list => Assert.Single(list));
    }

    [Fact]
    public async Task GetFilteredTransactionsAsync_MidFlightCancel_CancelsOnlyCallerWithoutPoisoningCache()
    {
        await SeedTransactionAsync(_accountAId, debit: 100m, credit: 0m);
        var args = new TransactionFilterArgs(Limit: 50, Offset: 0);

        _dbReadCount = 0;
        _readEnteredSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _readGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var callerACts = new CancellationTokenSource();
        var callerATask = _service.GetFilteredTransactionsAsync(args, ct: callerACts.Token);
        var callerBTask = _service.GetFilteredTransactionsAsync(args, ct: CancellationToken.None);

        await _readEnteredSignal.Task.WaitAsync(TimeSpan.FromSeconds(2));
        callerACts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => callerATask);

        // Release DB read — Caller B must still complete cleanly from the same Lazy<Task>
        _readGate.SetResult(true);
        var callerBResult = await callerBTask;

        Assert.Single(callerBResult);
        Assert.Equal(1, Volatile.Read(ref _dbReadCount));
    }

    [Fact]
    public async Task GetFilteredTransactionsAsync_PreCancelledToken_ThrowsBeforeTouchingDatabase()
    {
        _dbReadCount = 0;
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            _service.GetFilteredTransactionsAsync(new TransactionFilterArgs(), ct: cts.Token));

        Assert.Equal(0, Volatile.Read(ref _dbReadCount));
    }

    [Fact]
    public async Task ProfileSwappedMessage_EvictsStaleCache_AndActiveTransactionBypassesCache()
    {
        var args = new TransactionFilterArgs(Limit: 50, Offset: 0);

        // Prime cache with 0 rows
        Assert.Empty(await _service.GetFilteredTransactionsAsync(args));

        // Insert out-of-band directly in SQLite (simulating profile swap / stale cache)
        await SeedTransactionAsync(_accountAId, debit: 99m, credit: 0m);

        // Still stale until ProfileSwappedMessage arrives
        Assert.Empty(await _service.GetFilteredTransactionsAsync(args));

        // Broadcast ProfileSwappedMessage -> must evict cache
        Assert.NotNull(_profileSwappedHandler);
        _profileSwappedHandler!(new ProfileSwappedMessage());

        var fresh = await _service.GetFilteredTransactionsAsync(args);
        Assert.Single(fresh);

        // Active transaction bypass: uncommitted insert inside conn/tx must be visible immediately
        await using var conn = await OpenConnectionAsync();
        await using var tx = conn.BeginTransaction();

        await _service.InsertTransactionsAsync(new List<Transaction>
        {
            new()
            {
                Date = DateTime.Today,
                AccountId = _accountAId,
                Description = "UNCOMMITTED",
                Source = "UNCOMMITTED",
                Debit = 10m,
                Credit = 0m,
                TransactionHash = Guid.NewGuid().ToString("N"),
                RawAmountText = "Dr: 10.00"
            }
        }, conn, tx);

        var inTxRows = await _service.GetFilteredTransactionsAsync(args, conn, tx);
        Assert.Equal(2, inTxRows.Count);
        await tx.RollbackAsync();
    }

    [Fact]
    public void Dispose_UnregistersProfileSwappedHandler()
    {
        _service.Dispose();

        _brokerMock.Verify(b => b.Unregister<ProfileSwappedMessage>(_service), Times.Once);
    }

    // =========================================================================
    // HELPERS
    // =========================================================================

    private async Task<int> SeedTransactionAsync(
        int accountId,
        decimal debit,
        decimal credit,
        int? batchId = null,
        int? tagId = null,
        string source = "TEST_MERCHANT",
        ReviewFlags reviewStatus = ReviewFlags.None)
    {
        await using var conn = await OpenConnectionAsync();
        return await conn.ExecuteScalarAsync<int>(@"
            INSERT INTO Transactions (
                Date, AccountId, Description, Source, Credit, Debit,
                ImportBatchId, TagId, TransactionHash, ReviewStatus, RawAmountText
            )
            VALUES (
                @Date, @AccountId, @Source, @Source, @Credit, @Debit,
                @BatchId, @TagId, @Hash, @ReviewStatus, @RawAmountText
            );
            SELECT last_insert_rowid();",
            new
            {
                Date = DateTime.Today.ToString("yyyy-MM-dd"),
                AccountId = accountId,
                Source = source,
                Credit = credit,
                Debit = debit,
                BatchId = batchId,
                TagId = tagId,
                Hash = Guid.NewGuid().ToString("N"),
                ReviewStatus = (int)reviewStatus,
                RawAmountText = debit > 0 ? $"Dr: {debit:N2}" : $"Cr: {credit:N2}"
            });
    }

    private async Task<SqliteConnection> OpenConnectionAsync()
    {
        var conn = new SqliteConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await conn.ExecuteAsync("PRAGMA foreign_keys = ON;");
        return conn;
    }

    private Mock<IDatabaseService> CreateSqliteBackedDatabaseMock(string connectionString)
    {
        var mock = new Mock<IDatabaseService>();

        mock.Setup(d => d.ExecuteWithRetryAsync(
                It.IsAny<Func<IDbConnection, CancellationToken, Task>>(),
                It.IsAny<CancellationToken>()))
            .Returns<Func<IDbConnection, CancellationToken, Task>, CancellationToken>(async (action, ct) =>
            {
                await using var conn = new SqliteConnection(connectionString);
                await conn.OpenAsync(ct);
                await conn.ExecuteAsync("PRAGMA foreign_keys = ON;");
                await action(conn, ct);
            });

        mock.Setup(d => d.ExecuteWithRetryAsync(
                It.IsAny<Func<IDbConnection, CancellationToken, Task<List<Transaction>>>>(),
                It.IsAny<CancellationToken>()))
            .Returns<Func<IDbConnection, CancellationToken, Task<List<Transaction>>>, CancellationToken>(async (action, ct) =>
            {
                Interlocked.Increment(ref _dbReadCount);
                _readEnteredSignal?.TrySetResult(true);
                if (_readGate != null)
                    await _readGate.Task;

                await using var conn = new SqliteConnection(connectionString);
                await conn.OpenAsync(ct);
                await conn.ExecuteAsync("PRAGMA foreign_keys = ON;");
                return await action(conn, ct);
            });

        mock.Setup(d => d.ExecuteWithRetryAsync(
                It.IsAny<Func<IDbConnection, CancellationToken, Task<int>>>(),
                It.IsAny<CancellationToken>()))
            .Returns<Func<IDbConnection, CancellationToken, Task<int>>, CancellationToken>(async (action, ct) =>
            {
                await using var conn = new SqliteConnection(connectionString);
                await conn.OpenAsync(ct);
                await conn.ExecuteAsync("PRAGMA foreign_keys = ON;");
                return await action(conn, ct);
            });

        mock.Setup(d => d.ExecuteWithRetryAsync(
                It.IsAny<Func<IDbConnection, CancellationToken, Task<decimal>>>(),
                It.IsAny<CancellationToken>()))
            .Returns<Func<IDbConnection, CancellationToken, Task<decimal>>, CancellationToken>(async (action, ct) =>
            {
                await using var conn = new SqliteConnection(connectionString);
                await conn.OpenAsync(ct);
                await conn.ExecuteAsync("PRAGMA foreign_keys = ON;");
                return await action(conn, ct);
            });

        mock.Setup(d => d.ExecuteWithRetryAsync(
                It.IsAny<Func<IDbConnection, CancellationToken, Task<IReadOnlyList<Transaction>>>>(),
                It.IsAny<CancellationToken>()))
            .Returns<Func<IDbConnection, CancellationToken, Task<IReadOnlyList<Transaction>>>, CancellationToken>(async (action, ct) =>
            {
                await using var conn = new SqliteConnection(connectionString);
                await conn.OpenAsync(ct);
                await conn.ExecuteAsync("PRAGMA foreign_keys = ON;");
                return await action(conn, ct);
            });

        mock.Setup(d => d.ExecuteInTransactionWithRetryAsync(
                It.IsAny<Func<IDbConnection, IDbTransaction, CancellationToken, Task>>(),
                It.IsAny<CancellationToken>()))
            .Returns<Func<IDbConnection, IDbTransaction, CancellationToken, Task>, CancellationToken>(async (action, ct) =>
            {
                await using var conn = new SqliteConnection(connectionString);
                await conn.OpenAsync(ct);
                await conn.ExecuteAsync("PRAGMA foreign_keys = ON;");
                await using var tx = conn.BeginTransaction();
                try
                {
                    await action(conn, tx, ct);
                    await tx.CommitAsync(ct);
                }
                catch
                {
                    await tx.RollbackAsync(CancellationToken.None);
                    throw;
                }
            });

        return mock;
    }
}