using System;
using System.Collections.Generic;

namespace IncomeExpenditureTracker.Models;

/// <summary>
/// Bitwise flags marking transactions that need review or hold special structural states.
/// Because values are powers of 2 (1, 2, 4, 8, 16, 32), multiple flags can stack on one row
/// (e.g., InvalidAmount (1) + MissingTag (8) = 9).
/// </summary>
[Flags]
public enum ReviewFlags
{
    None = 0,
    InvalidAmount = 1,
    InvalidDate = 2,
    MissingPayee = 4,
    MissingTag = 8,
    IsSplitParent = 16,
    InvalidDescription = 32,
    IsTransferParent = 64,

    // Combined mask (16 | 64 = 80) for SQL and C# balance/sweep exclusion.
    StructuralParentMask = IsSplitParent | IsTransferParent
}

/// <summary>
/// A single top-level ledger entry (Standard, Split Parent, or Transfer Parent)
/// with its pre-ordered child rows already hydrated by the Orchestrator.
/// </summary>
public sealed record HydratedTransactionNodeDto(
    Transaction Root,
    IReadOnlyList<Transaction> Children
);

/// <summary>
/// Single-consistency page result returned by TransactionReviewOrchestrator.GetHydratedPageAsync.
/// </summary>
public sealed record HydratedTransactionPageDto(
    IReadOnlyList<HydratedTransactionNodeDto> Items,
    int TotalCount,
    decimal FilteredAccountBalance
);

/// <summary>
/// Payload sent from the UI to update a single transaction row inside a batch commit.
/// </summary>
public record TransactionCorrectionDTO
{
    public int TransactionId { get; init; }
    public string Source { get; init; } = string.Empty;         // Cleaned merchant key used for retroactive sweeps
    public string RawDescription { get; init; } = string.Empty; // Original bank text used for Tag Engine learning
    public DateTime Date { get; init; }
    public decimal Debit { get; init; }
    public decimal Credit { get; init; }
    public int? PayeeId { get; init; }
    public int? TargetTagId { get; init; }
    public string Memo { get; init; } = string.Empty;
    public ReviewFlags ReviewStatus { get; init; }              // Recalculated authoritatively on the backend

    /// <summary>
    /// True when this edit targets a child row of a split transaction.
    /// Tells the orchestrator NOT to sweep this row's Tag/Payee across other rows from the same merchant
    /// and NOT to train the AI tagger on a single split allocation.
    /// </summary>
    public bool IsSplitChild { get; init; }
}

/// <summary>
/// Lightweight value type (struct) carrying filter, sort, and pagination settings to SQLite.
/// </summary>
public readonly record struct TransactionFilterArgs(
    IReadOnlyList<int>? BatchIds = null,
    IReadOnlyList<int>? AccountIds = null,
    IReadOnlyList<int>? TagIds = null,
    IReadOnlyList<int>? PayeeIds = null,
    string? Source = null,
    string? SearchText = null,
    bool? IsTriageMode = null,
    ReviewFlags? SpecificError = null,
    DateTime? DateFrom = null,
    DateTime? DateTo = null,
    TransactionTypeFilter TypeFilter = TransactionTypeFilter.All,
    string SortBy = "Date",
    bool SortDescending = true,
    int? Limit = 50,
    int? Offset = 0
);

/// <summary>
/// Envelope returning one page of rows alongside the total matching row count.
/// </summary>
public class PagedResult<T>
{
    public IReadOnlyCollection<T> Items { get; init; } = new List<T>();
    public int TotalCount { get; init; }
}

/// <summary>
/// Filters the ledger by structural transaction type.
/// </summary>
public enum TransactionTypeFilter
{
    All = 0,
    SplitsOnly = 1,
    TransfersOnly = 2
}