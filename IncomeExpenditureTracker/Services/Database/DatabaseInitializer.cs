using Dapper;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Entities;

namespace IncomeExpenditureTracker.Services.Database;

/// <summary>
/// Responsible for establishing the baseline SQLite database schema,
/// relational constraints, performance indexes, and initial domain seeding upon application startup.
/// </summary>
public class DatabaseInitializer : IDatabaseInitializer
{
    private readonly IDatabaseService _database;
    private readonly ISynonymService _synonymService;
    private readonly ILogger<DatabaseInitializer> _logger;

    public DatabaseInitializer(
        IDatabaseService database,
        ISynonymService synonymService,
        ILogger<DatabaseInitializer> logger)
    {
        _database = database;
        _synonymService = synonymService;
        _logger = logger;
    }

    /// <summary>
    /// Executes schema DDL and baseline seeding within the resilient retry wrapper.
    /// </summary>
    public async Task InitializeAsync()
    {
        try
        {
            _logger.LogInformation("Starting database initialization and schema validation...");

            // -------------------------------------------------------------------------
            // ARCHITECTURAL GUARDRAIL: RESILIENT EXECUTION
            // -------------------------------------------------------------------------
            // Every database command goes through ExecuteWithRetryAsync, which automatically
            // turns on WAL mode (allows reading & writing at the same time) and Foreign Keys
            // (stops broken references between tables).
            // -------------------------------------------------------------------------
            await _database.ExecuteWithRetryAsync(async (connection, cancelToken) =>
            {
                var schemaDdl = @"

                CREATE TABLE IF NOT EXISTS UserSettings (
                    SettingKey TEXT PRIMARY KEY,
                    SettingValue TEXT NOT NULL,
                    UpdatedAt DATETIME DEFAULT (datetime('now'))
                );

                ------------------------------------------------------------
                -- CATEGORIES
                ------------------------------------------------------------
                -- Top-level spending/income folders (e.g., Income, Expense, Investment).
                ------------------------------------------------------------

                CREATE TABLE IF NOT EXISTS Categories (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Name TEXT UNIQUE,
                    CreatedDate DATETIME DEFAULT (datetime('now'))
                );

                ------------------------------------------------------------
                -- SUBCATEGORIES
                ------------------------------------------------------------
                -- Sub-folders inside a Category (e.g., Expense -> Food, Travel).
                ------------------------------------------------------------

                CREATE TABLE IF NOT EXISTS SubCategories (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Name TEXT,
                    CategoryId INTEGER,
                    CreatedDate DATETIME DEFAULT (datetime('now')),
                    FOREIGN KEY(CategoryId) REFERENCES Categories(Id),
                    UNIQUE(Name, CategoryId)
                );

                ------------------------------------------------------------
                -- TAGS
                ------------------------------------------------------------
                -- The primary label attached to a transaction (e.g., Swiggy, Salary).
                -- 'Tag is King': Categories/SubCategories are optional folders; Tags do the real work.
                ------------------------------------------------------------

                CREATE TABLE IF NOT EXISTS Tags (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL UNIQUE,
                    SubCategoryId INTEGER,
                    CreatedDate DATETIME DEFAULT (datetime('now')),
                    FOREIGN KEY(SubCategoryId) REFERENCES SubCategories(Id)
                );

                ------------------------------------------------------------
                -- TAG RULES
                ------------------------------------------------------------
                -- Keyword rules that teach the app how to auto-tag future statements.
                ------------------------------------------------------------

                CREATE TABLE IF NOT EXISTS TagRules (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Keyword TEXT NOT NULL,
                    TagId INTEGER NOT NULL,
                    Priority INTEGER DEFAULT 10,
                    CreatedDate DATETIME DEFAULT (datetime('now')),
                    FOREIGN KEY(TagId) REFERENCES Tags(Id),
                    CONSTRAINT unique_tagRule UNIQUE(Keyword, TagId)
                );

                -- Speeds up auto-tagging keyword lookups and rule cleanup when a Tag changes.
                CREATE INDEX IF NOT EXISTS idx_tagrules_keyword ON TagRules(Keyword);
                CREATE INDEX IF NOT EXISTS idx_tagrules_tagid ON TagRules(TagId);

                ------------------------------------------------------------
                -- ENTITIES
                ------------------------------------------------------------
                -- Financial institutions (e.g., Axis Bank, HDFC, Zerodha).
                ------------------------------------------------------------

                CREATE TABLE IF NOT EXISTS Entities (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL UNIQUE,
                    Country TEXT,
                    CreatedDate DATETIME DEFAULT (datetime('now'))
                );

                ------------------------------------------------------------
                -- ACCOUNTS
                ------------------------------------------------------------
                -- Individual bank accounts or credit cards belonging to an Entity.
                ------------------------------------------------------------

                CREATE TABLE IF NOT EXISTS Accounts (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    AccountNumber TEXT,
                    CardNumber TEXT,
                    EntityId INTEGER,
                    EntityName TEXT,
                    AccountType TEXT,
                    Currency TEXT,
                    CreatedDate DATETIME DEFAULT (datetime('now')),
                    CreditLimit TEXT,
                    FOREIGN KEY(EntityId) REFERENCES Entities(Id),

                    -- Prevents duplicate Account/Card numbers inside the same bank,
                    -- while still allowing card-only or account-only rows.
                    UNIQUE(EntityId, AccountNumber),
                    UNIQUE(EntityId, CardNumber),

                    -- Guarantees every account has at least an AccountNumber OR a CardNumber.
                    CHECK (
                        (AccountNumber IS NOT NULL AND AccountNumber != '') OR
                        (CardNumber IS NOT NULL AND CardNumber != '')
                    )
                );

                CREATE INDEX IF NOT EXISTS idx_accounts_entityid ON Accounts(EntityId);

                ------------------------------------------------------------
                -- PAYEES & PAYEE MAPPINGS
                ------------------------------------------------------------
                -- Declared BEFORE Transactions so the foreign key order is strictly top-down.
                -- Payees store clean merchant/person names for tax (AIS) reporting.
                -- PayeeMappings acts like a fast phonebook: raw cleaned text -> PayeeId.
                ------------------------------------------------------------

                CREATE TABLE IF NOT EXISTS Payees (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL UNIQUE,
                    IsDefaultIncomeSource BOOLEAN NOT NULL DEFAULT 0,
                    CreatedDate DATETIME DEFAULT (datetime('now'))
                );

                CREATE TABLE IF NOT EXISTS PayeeMappings (
                    CleanedDescription TEXT PRIMARY KEY,
                    PayeeId INTEGER NOT NULL,
                    FOREIGN KEY(PayeeId) REFERENCES Payees(Id) ON DELETE CASCADE
                );

                ------------------------------------------------------------
                -- IMPORT BATCHES
                ------------------------------------------------------------
                -- Declared BEFORE Transactions so foreign key references resolve top-down.
                -- Tracks every uploaded statement file so an entire import can be undone cleanly.
                ------------------------------------------------------------

                CREATE TABLE IF NOT EXISTS ImportBatches (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    FileName TEXT,
                    Source TEXT,
                    ImportDate DATETIME DEFAULT (datetime('now')),
                    AccountId INTEGER,
                    FOREIGN KEY(AccountId) REFERENCES Accounts(Id)
                );

                ------------------------------------------------------------
                -- TRANSACTIONS
                ------------------------------------------------------------
                -- Core ledger table storing all imported bank/card rows, split children,
                -- and transfer links.
                ------------------------------------------------------------

                CREATE TABLE IF NOT EXISTS Transactions (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Date TEXT NOT NULL,
                    AccountId INTEGER,
                    Description TEXT,
                    Source TEXT,
                    Credit REAL NOT NULL DEFAULT 0,
                    Debit REAL NOT NULL DEFAULT 0,
                    ImportBatchId INTEGER,
                    TagId INTEGER,
                    PayeeId INTEGER,
                    TransactionHash TEXT NOT NULL UNIQUE,
                    CreatedDate DATETIME DEFAULT (datetime('now')),
                    ReviewStatus INTEGER DEFAULT 0,
                    RawAmountText TEXT NOT NULL,
                    -- Phase 9 Columns
                    Memo TEXT,
                    ParentTransactionId INTEGER,
                    LinkedTransactionId INTEGER,

                    FOREIGN KEY(AccountId) REFERENCES Accounts(Id) ON DELETE RESTRICT,
                    FOREIGN KEY(TagId) REFERENCES Tags(Id) ON DELETE SET NULL,
                    FOREIGN KEY(PayeeId) REFERENCES Payees(Id) ON DELETE RESTRICT,
                    FOREIGN KEY(ImportBatchId) REFERENCES ImportBatches(Id) ON DELETE CASCADE,
                    -- Deleting or reverting a Split Parent automatically deletes all its child rows.
                    FOREIGN KEY(ParentTransactionId) REFERENCES Transactions(Id) ON DELETE CASCADE,
                    -- Deleting one side of a Transfer automatically clears the link on the other side.
                    FOREIGN KEY(LinkedTransactionId) REFERENCES Transactions(Id) ON DELETE SET NULL
                );

                ------------------------------------------------------------
                -- TRANSACTION PERFORMANCE INDEXES (Phase 9.1 Optimization)
                ------------------------------------------------------------
                -- Think of indexes like the index at the back of a textbook:
                -- instead of reading every single page (full table scan) to find matching rows,
                -- SQLite jumps straight to the exact rows in milliseconds.
                ------------------------------------------------------------

                -- 1. Account filtering & Selected Accounts balance totals.
                CREATE INDEX IF NOT EXISTS idx_transactions_accountid
                    ON Transactions(AccountId);

                -- 2. Exact-match merchant lookups by sanitized Source.
                CREATE INDEX IF NOT EXISTS idx_transactions_source
                    ON Transactions(Source);

                -- 3. Split-family lookups: makes loading split children, reverting splits,
                --    and checking child rows during Tag/Payee/Search filters instant.
                CREATE INDEX IF NOT EXISTS idx_transactions_parentid
                    ON Transactions(ParentTransactionId);

                -- 4. Default Ledger pagination: keeps top-level rows (ParentTransactionId IS NULL)
                --    already sorted newest-first so SQLite doesn't have to re-sort the whole table
                --    every time you open the ledger or turn a page.
                CREATE INDEX IF NOT EXISTS idx_transactions_toplevel_date
                    ON Transactions(ParentTransactionId, Date DESC, Id DESC);

                -- 5. Import Batch filter & fast 'Revert Batch' deletion.
                CREATE INDEX IF NOT EXISTS idx_transactions_importbatchid
                    ON Transactions(ImportBatchId);

                -- 6. Multi-select Tag & Payee filters (also speeds up Phase 9.2 Analytics & AIS reports).
                CREATE INDEX IF NOT EXISTS idx_transactions_tagid
                    ON Transactions(TagId);
                CREATE INDEX IF NOT EXISTS idx_transactions_payeeid
                    ON Transactions(PayeeId);

                -- 7. Partial index for Linked Transfers: only indexes rows that ARE transfers,
                --    keeping the index tiny on disk while making transfer unlinking instant.
                CREATE INDEX IF NOT EXISTS idx_transactions_linkedid
                    ON Transactions(LinkedTransactionId)
                    WHERE LinkedTransactionId IS NOT NULL;

                -- 8. Partial index for Retroactive Tag Sweeps: excludes split parents (16),
                --    transfer parents (64), and any child rows (split lines / transfer legs).
                CREATE INDEX IF NOT EXISTS idx_transactions_sweep_tag
                    ON Transactions(Source)
                    WHERE TagId IS NULL AND ParentTransactionId IS NULL AND (ReviewStatus & 80) = 0;

                -- 9. Covering partial index for child lookups when filtering by AccountId.
                CREATE INDEX IF NOT EXISTS idx_transactions_parent_account
                    ON Transactions(ParentTransactionId, AccountId)
                    WHERE ParentTransactionId IS NOT NULL;

                -- Running Balance View: excludes both Split Parents (16) and Transfer Parents (64)
                -- so structural parent rows are never summed into account balances.
                CREATE VIEW IF NOT EXISTS vw_TransactionBalances AS
                SELECT
                    t.*,
                    SUM(CASE WHEN (t.ReviewStatus & 80) = 0 THEN (t.Credit - t.Debit) ELSE 0 END) OVER (
                        PARTITION BY t.AccountId
                        ORDER BY t.Date ASC, t.Id ASC
                    ) AS RunningBalance
                FROM Transactions t;

                ------------------------------------------------------------
                -- SYNONYMS (HYBRID DOMAIN ISOLATION SCHEMA)
                ------------------------------------------------------------
                -- Helps the Import Hub recognize different bank column names automatically.
                -- Category ('TRANSACTION' vs 'METADATA') keeps table headers separate from account fields.
                ------------------------------------------------------------

                CREATE TABLE IF NOT EXISTS Synonyms (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    FieldType TEXT NOT NULL,
                    Synonym TEXT NOT NULL,
                    Priority INTEGER DEFAULT 10,
                    Category TEXT NOT NULL,
                    CreatedDate DATETIME DEFAULT (datetime('now')),
                    CONSTRAINT unique_synonym UNIQUE(FieldType, Synonym, Category)
                );";

                // Execute schema DDL asynchronously
                await connection.ExecuteAsync(schemaDdl);

                await ApplySchemaMigrationsAsync();
            }, CancellationToken.None);

            // Seed the system fallback "Misc" tag (ID 999) used for safe re-parenting when a tag is deleted
            await _database.ExecuteWithRetryAsync(async (c, cancelToken) =>
            {
                const string seedSql = @"
                    INSERT OR IGNORE INTO Tags (Id, Name, SubCategoryId)
                        VALUES (999, @MiscTag, NULL);
                ";

                await c.ExecuteAsync(seedSql, new
                {
                    MiscTag = SystemConstants.MiscTag
                });
            }, CancellationToken.None);

            // Seed default domain enum field types for both TRANSACTION and METADATA
            var fieldTypeGroups = new[]
            {
                (Category: "TRANSACTION", Fields: Enum.GetNames(typeof(TransactionColumnField)).Select(f => f.ToUpperInvariant())),
                (Category: "METADATA", Fields: Enum.GetNames(typeof(MetadataField)).Select(f => f.ToUpperInvariant()))
            };

            foreach (var group in fieldTypeGroups)
            {
                await _synonymService.SeedDefaultFieldTypesAsync(group.Fields, group.Category);
            }

            // Seed default bank statement header synonyms (INSERT OR IGNORE skips duplicates safely)
            await _database.ExecuteWithRetryAsync(async (connection, cancelToken) =>
            {
                var seedSql = @"
                    INSERT OR IGNORE INTO Synonyms (FieldType, Synonym, Priority, Category) VALUES
                        -- Transaction header seeds
                        ('DATE','DATE',50, 'TRANSACTION'),
                        ('DATE','TXN DATE',80, 'TRANSACTION'),
                        ('DATE','TRANSACTION DATE',100, 'TRANSACTION'),
                        ('DATE','VALUE DATE',20, 'TRANSACTION'),

                        ('DESCRIPTION','DESCRIPTION',100, 'TRANSACTION'),
                        ('DESCRIPTION','NARRATION',90, 'TRANSACTION'),
                        ('DESCRIPTION','REMARKS',80, 'TRANSACTION'),
                        ('DESCRIPTION','DETAILS',70, 'TRANSACTION'),
                        ('DESCRIPTION', 'Memo', 80, 'TRANSACTION'),

                        ('DEBIT','DEBIT',100, 'TRANSACTION'),
                        ('DEBIT','WITHDRAWAL',90, 'TRANSACTION'),
                        ('DEBIT','DR',70, 'TRANSACTION'),

                        ('CREDIT','CREDIT',100, 'TRANSACTION'),
                        ('CREDIT','DEPOSIT',90, 'TRANSACTION'),
                        ('CREDIT','CR',70, 'TRANSACTION'),

                        ('AMOUNT', 'Amount', 100, 'TRANSACTION'),
                        ('AMOUNT', 'Amount ($)', 80, 'TRANSACTION'),
                        ('AMOUNT', 'Balance', 100, 'TRANSACTION'),

                        -- Metadata / Account Details seeds
                        ('ACCOUNT_NUMBER', 'Account Number', 100, 'METADATA'),
                        ('ACCOUNT_NUMBER', 'Account No', 90, 'METADATA'),
                        ('ACCOUNT_NUMBER', 'Acct No', 80, 'METADATA'),
                        ('ACCOUNT_NUMBER', 'A/C No', 70, 'METADATA'),

                        ('CARD_NUMBER', 'Card Number', 100, 'METADATA'),
                        ('CARD_NUMBER', 'Card No', 90, 'METADATA'),
                        ('CARD_NUMBER', 'Credit Card Number', 80, 'METADATA'),
                        ('CARD_NUMBER', 'Card Ending In', 70, 'METADATA'),

                        ('ACCOUNT_TYPE', 'Account Type', 100, 'METADATA'),
                        ('ACCOUNT_TYPE', 'Type of Account', 90, 'METADATA'),
                        ('ACCOUNT_TYPE', 'Product Type', 80, 'METADATA'),

                        ('CURRENCY', 'Currency', 100, 'METADATA'),
                        ('CURRENCY', 'Curr', 90, 'METADATA'),
                        ('CURRENCY', 'Statement Currency', 80, 'METADATA'),

                        ('CREDIT_LIMIT', 'Credit Limit', 100, 'METADATA'),
                        ('CREDIT_LIMIT', 'Total Credit Limit', 90, 'METADATA'),
                        ('CREDIT_LIMIT', 'Assigned Limit', 80, 'METADATA'),

                        ('ENTITY_NAME', 'Account Holder', 100, 'METADATA'),
                        ('ENTITY_NAME', 'Customer Name', 90, 'METADATA'),
                        ('ENTITY_NAME', 'Entity Name', 80, 'METADATA'),
                        ('ENTITY_NAME', 'Name', 70, 'METADATA');";

                await connection.ExecuteAsync(seedSql);
            }, CancellationToken.None);

            _logger.LogInformation("Database schema initialization and baseline seeding completed successfully.");

#if DEBUG
            // Temporary Debug-only helper: seeds 1 Debit + 1 Credit (500.00 each across 2 accounts)
            // so you can test Link Transfer, Expand/Collapse, and Unlink Transfer in the live UI.
            // Safe to comment out once transfer QA is complete.
            await _database.ExecuteWithRetryAsync(async (connection, cancelToken) =>
            {
                await SeedTransferTestPairAsync(connection);
            }, CancellationToken.None);
#endif
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Critical database failure during schema initialization. The application cannot start safely.");
            throw;
        }
    }


    private const int CurrentSchemaVersion = 2;

    private async Task ApplySchemaMigrationsAsync()
    {
        var currentVersion = await _database.ExecuteWithRetryAsync(
            (conn, ct) => conn.ExecuteScalarAsync<int>("PRAGMA user_version;"),
            CancellationToken.None);

        if (currentVersion >= CurrentSchemaVersion)
            return;

        _logger.LogInformation(
            "Migrating database schema from v{OldVersion} to v{NewVersion} (Persisted Transfer Parents)...",
            currentVersion, CurrentSchemaVersion);

        await _database.ExecuteInTransactionWithRetryAsync(async (conn, tx, ct) =>
        {
            if (currentVersion < 2)
            {
                await MigrateLegacyTransfersToParentsAsync(conn, tx);

                // Refresh view and partial indexes on existing v0/v1 vaults.
                await conn.ExecuteAsync(@"
                DROP VIEW IF EXISTS vw_TransactionBalances;
                CREATE VIEW vw_TransactionBalances AS
                SELECT
                    t.*,
                    SUM(CASE WHEN (t.ReviewStatus & 80) = 0 THEN (t.Credit - t.Debit) ELSE 0 END) OVER (
                        PARTITION BY t.AccountId
                        ORDER BY t.Date ASC, t.Id ASC
                    ) AS RunningBalance
                FROM Transactions t;

                DROP INDEX IF EXISTS idx_transactions_sweep_tag;
                CREATE INDEX idx_transactions_sweep_tag
                    ON Transactions(Source)
                    WHERE TagId IS NULL AND ParentTransactionId IS NULL AND (ReviewStatus & 80) = 0;

                CREATE INDEX IF NOT EXISTS idx_transactions_parent_account
                    ON Transactions(ParentTransactionId, AccountId)
                    WHERE ParentTransactionId IS NOT NULL;
            ", transaction: tx);
            }

            await conn.ExecuteAsync($"PRAGMA user_version = {CurrentSchemaVersion};", transaction: tx);
        }, CancellationToken.None);

        _logger.LogInformation("Database schema migration to v{NewVersion} completed.", CurrentSchemaVersion);
    }


#pragma warning disable CS0618 // Legacy migration intentionally reads LinkedTransactionId
    private static async Task MigrateLegacyTransfersToParentsAsync(
        System.Data.IDbConnection conn,
        System.Data.IDbTransaction tx)
    {
        var legacyLegs = (await conn.QueryAsync<Transaction>(@"
        SELECT * FROM Transactions
        WHERE LinkedTransactionId IS NOT NULL
        ORDER BY Id ASC;", transaction: tx)).ToList();

        if (legacyLegs.Count == 0)
            return;

        var accountsById = (await conn.QueryAsync<(int Id, string? EntityName, string? AccountType)>(
            "SELECT Id, EntityName, AccountType FROM Accounts;", transaction: tx))
            .ToDictionary(
                a => a.Id,
                a => string.IsNullOrWhiteSpace(a.AccountType)
                    ? (a.EntityName ?? $"Account {a.Id}")
                    : $"{a.EntityName ?? "Account"} ({a.AccountType})");

        var byId = legacyLegs.ToDictionary(t => t.Id);
        var visited = new HashSet<int>();

        foreach (var leg in legacyLegs)
        {
            if (visited.Contains(leg.Id) || !leg.LinkedTransactionId.HasValue)
                continue;

            if (!byId.TryGetValue(leg.LinkedTransactionId.Value, out var counterpart))
            {
                // Broken one-sided link: clear it so it doesn't stay orphaned.
                await conn.ExecuteAsync(
                    "UPDATE Transactions SET LinkedTransactionId = NULL WHERE Id = @Id;",
                    new { leg.Id }, transaction: tx);
                visited.Add(leg.Id);
                continue;
            }

            visited.Add(leg.Id);
            visited.Add(counterpart.Id);

            var (debitLeg, creditLeg) = leg.Debit > 0m ? (leg, counterpart) : (counterpart, leg);
            var fromLabel = debitLeg.AccountId.HasValue && accountsById.TryGetValue(debitLeg.AccountId.Value, out var f)
                ? f : $"Account {debitLeg.AccountId}";
            var toLabel = creditLeg.AccountId.HasValue && accountsById.TryGetValue(creditLeg.AccountId.Value, out var t)
                ? t : $"Account {creditLeg.AccountId}";

            var summary = $"{fromLabel} → {toLabel}";
            var minId = Math.Min(debitLeg.Id, creditLeg.Id);
            var maxId = Math.Max(debitLeg.Id, creditLeg.Id);
            var hash = $"XFER_PARENT_{minId}_{maxId}";

            var parentId = await conn.ExecuteScalarAsync<int>(@"
            INSERT INTO Transactions (
                Date, AccountId, Description, Source,
                Credit, Debit, ImportBatchId, TagId, PayeeId,
                TransactionHash, ReviewStatus, RawAmountText,
                Memo, ParentTransactionId, LinkedTransactionId
            )
            VALUES (
                @Date, NULL, @Summary, @Summary,
                @Credit, @Debit, NULL, @TagId, NULL,
                @Hash, @ReviewStatus, @RawAmountText,
                @Memo, NULL, NULL
            );
            SELECT last_insert_rowid();",
                new
                {
                    Date = debitLeg.Date.ToString("yyyy-MM-dd"),
                    Summary = summary,
                    Credit = creditLeg.Credit,
                    Debit = debitLeg.Debit,
                    TagId = debitLeg.TagId ?? creditLeg.TagId,
                    Hash = hash,
                    ReviewStatus = (int)ReviewFlags.IsTransferParent,
                    RawAmountText = $"Transfer: {debitLeg.Debit:F2}",
                    Memo = !string.IsNullOrWhiteSpace(debitLeg.Memo) ? debitLeg.Memo : creditLeg.Memo
                }, transaction: tx);

            await conn.ExecuteAsync(@"
            UPDATE Transactions
            SET ParentTransactionId = @ParentId,
                LinkedTransactionId = NULL
            WHERE Id IN (@DebitId, @CreditId);",
                new { ParentId = parentId, DebitId = debitLeg.Id, CreditId = creditLeg.Id },
                transaction: tx);
        }
    }

#pragma warning restore CS0618

#if DEBUG
    private static async Task SeedTransferTestPairAsync(System.Data.IDbConnection connection)
    {
        // Ensure at least 2 distinct accounts exist so same-account transfer validation passes.
        var accountIds = (await connection.QueryAsync<int>(
            "SELECT Id FROM Accounts ORDER BY Id ASC LIMIT 2;")).ToList();

        if (accountIds.Count < 2)
        {
            await connection.ExecuteAsync(@"
                INSERT OR IGNORE INTO Entities (Name, Country) VALUES ('Debug Test Bank', 'IN');");

            var entityId = await connection.ExecuteScalarAsync<int>(
                "SELECT Id FROM Entities WHERE Name = 'Debug Test Bank';");

            if (accountIds.Count == 0)
            {
                await connection.ExecuteAsync(@"
                    INSERT OR IGNORE INTO Accounts (AccountNumber, EntityId, EntityName, AccountType, Currency)
                    VALUES ('99990001', @EntityId, 'Debug Test Bank', 'Savings', 'INR');",
                    new { EntityId = entityId });
            }

            await connection.ExecuteAsync(@"
                INSERT OR IGNORE INTO Accounts (AccountNumber, EntityId, EntityName, AccountType, Currency)
                VALUES ('99990002', @EntityId, 'Debug Test Bank', 'Savings', 'INR');",
                new { EntityId = entityId });

            accountIds = (await connection.QueryAsync<int>(
                "SELECT Id FROM Accounts ORDER BY Id ASC LIMIT 2;")).ToList();
        }

        if (accountIds.Count < 2) return;

        // Seed 1 Debit on Account 1 and 1 matching Credit on Account 2 (500.00 each).
        // INSERT OR IGNORE on TransactionHash guarantees idempotency across app restarts.
        const string seedTransferSql = @"
            INSERT OR IGNORE INTO Transactions
            (
                Date, AccountId, Description, Source, Credit, Debit,
                TagId, TransactionHash, ReviewStatus, RawAmountText, Memo
            )
            VALUES
            (
                @Date, @DebitAccountId,
                'DEBUG TEST TRANSFER OUT TO SAVINGS 0002', 'DEBUG TRANSFER OUT',
                0, 500.00, 999, 'DEV_SEED_TRANSFER_DR_1', 0, 'Dr: 500.00', 'Debug transfer test (Debit leg)'
            ),
            (
                @Date, @CreditAccountId,
                'DEBUG TEST TRANSFER IN FROM ACCOUNT 0001', 'DEBUG TRANSFER IN',
                500.00, 0, 999, 'DEV_SEED_TRANSFER_CR_1', 4, 'Cr: 500.00', 'Debug transfer test (Credit leg)'
            );";

        await connection.ExecuteAsync(seedTransferSql, new
        {
            Date = DateTime.Today.ToString("yyyy-MM-dd"),
            DebitAccountId = accountIds[0],
            CreditAccountId = accountIds[1]
        });
    }
#endif
}