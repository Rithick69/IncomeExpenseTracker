using System;
using System.Collections.Generic;

namespace IncomeExpenditureTracker.Models;

public sealed class StagedBatchRequest
{
    public List<TransactionCorrectionDTO> Edits { get; init; } = new();
    public List<(int ParentId, List<Transaction> Children)> Splits { get; init; } = new();
    public List<int> RevertSplitParentIds { get; init; } = new();
    public List<int> UnlinkTransferIds { get; init; } = new();
    public List<(int DebitId, int CreditId, int TransferTagId, string? Memo)> Transfers { get; init; } = new();
}