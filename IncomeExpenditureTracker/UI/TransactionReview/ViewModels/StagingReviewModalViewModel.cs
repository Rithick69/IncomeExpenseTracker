using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Messaging;
using IncomeExpenditureTracker.Services.Orchestration;
using IncomeExpenditureTracker.UI.Shared;

namespace IncomeExpenditureTracker.UI.TransactionReview;

/// <summary>
/// Defines the type of staged ledger mutation queued in the Checkout Cart.
/// Declared at namespace scope so all Ledger ViewModels resolve it directly.
/// </summary>
public enum StagedOperationType
{
    Edit = 0,
    Split = 1,
    RevertSplit = 2,
    LinkTransfer = 3,
    UnlinkTransfer = 4
}

/// <summary>
/// ViewModel for the StagingReviewModal - a full-screen overlay for reviewing staged transaction updates
/// before committing them to the database atomically.
/// Maintains O(1) lookup indexes over StagedCorrections for fast guard checks and off-thread grid hydration.
/// </summary>
public partial class StagingReviewModalViewModel : ViewModelBase
{
    private readonly ITransactionReviewOrchestrator _orchestrator;
    private readonly IMasterDataOrchestrator _masterDataOrchestrator;

    // O(1) internal indexes kept in sync with StagedCorrections
    private readonly Dictionary<int, TransactionCorrectionRowViewModel> _byAffectedTxId = new();
    private readonly Dictionary<int, TransactionCorrectionRowViewModel> _editsByTxId = new();
    private bool _isBatchUpdating;

    // =============================================================================
    // MODAL VISIBILITY & CONTROL
    // =============================================================================

    [ObservableProperty]
    private bool _isVisible = false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCommit))]
    private bool _isCommitting = false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCommit))]
    private bool _isDiscarding = false;

    public bool CanCommit => TotalEditsCount > 0 && !IsCommitting && !IsDiscarding;

    /// <summary>
    /// Flattened view of StagedCorrections + any Split/Transfer child preview lines.
    /// Uses RangeObservableCollection to emit a single Reset instead of item-by-item churn.
    /// </summary>
    public RangeObservableCollection<TransactionCorrectionRowViewModel> DisplayRows { get; } = new();

    // =============================================================================
    // STAGED CORRECTIONS DATA
    // =============================================================================

    public ObservableCollection<TransactionCorrectionRowViewModel> StagedCorrections { get; } = new();

    public int TotalEditsCount => StagedCorrections.Count;

    public string FooterSummary => IsCommitting
        ? $"Committing {TotalEditsCount} staged changes..."
        : $"Total Edits: {TotalEditsCount} | Ready to Commit";

    public Action? CloseAction { get; set; }
    public Func<bool, Task>? OnCommitCompletedAsync { get; set; }
    public Func<Task>? OnDiscardCompletedAsync { get; set; }

    // =============================================================================
    // CONSTRUCTOR & INITIALIZATION
    // =============================================================================

    public StagingReviewModalViewModel(
        ITransactionReviewOrchestrator orchestrator,
        IMasterDataOrchestrator masterDataOrchestrator,
        IApplicationBroker broker)
        : base(broker)
    {
        _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
        _masterDataOrchestrator = masterDataOrchestrator ?? throw new ArgumentNullException(nameof(masterDataOrchestrator));

        StagedCorrections.CollectionChanged += OnStagedCorrectionsCollectionChanged;
    }

    // =============================================================================
    // O(1) STAGING INDEXES, BATCH MUTATIONS & SNAPSHOTS
    // =============================================================================

    /// <summary>
    /// Executes multiple StagedCorrections mutations while deferring index & DisplayRows rebuilds
    /// until the batch finishes (turns O(N^2) bulk staging into O(N)).
    /// </summary>
    public void ExecuteBatch(Action batchAction)
    {
        ArgumentNullException.ThrowIfNull(batchAction);
        _isBatchUpdating = true;
        try
        {
            batchAction();
        }
        finally
        {
            _isBatchUpdating = false;
            RebuildIndexesAndDisplayRows();
        }
    }

    /// <summary>O(1) lookup for an existing staged Edit on a transaction.</summary>
    public bool TryGetStagedEdit(int transactionId, out TransactionCorrectionRowViewModel? edit)
        => _editsByTxId.TryGetValue(transactionId, out edit);

    /// <summary>Removes any staged operation touching any of the provided transaction IDs.</summary>
    public void RemoveOperationsForIds(params int[] transactionIds)
    {
        if (transactionIds == null || transactionIds.Length == 0) return;

        var toRemove = new HashSet<TransactionCorrectionRowViewModel>();
        foreach (var id in transactionIds)
        {
            if (_byAffectedTxId.TryGetValue(id, out var existing))
                toRemove.Add(existing);
        }

        if (toRemove.Count == 0) return;

        foreach (var item in toRemove)
            StagedCorrections.Remove(item);
    }

    /// <summary>Returns an immutable snapshot of staged edits safe to pass into Task.Run.</summary>
    public Dictionary<int, TransactionCorrectionRowViewModel> GetStagedEditsSnapshot()
        => new(_editsByTxId);

    /// <summary>Returns an immutable snapshot of all affected transaction IDs safe to pass into Task.Run.</summary>
    public HashSet<int> GetAffectedTransactionIdsSnapshot()
        => new(_byAffectedTxId.Keys);

    /// <summary>O(1): True if the row already has ANY staged operation.</summary>
    public bool HasAnyStagedOperation(int transactionId)
        => _byAffectedTxId.ContainsKey(transactionId);

    /// <summary>
    /// O(1): True if the row has a structural staged operation (Split, RevertSplit, Link/Unlink Transfer)
    /// that must not be silently overwritten by a Bulk Edit.
    /// </summary>
    public bool HasConflictingStagedOperation(int transactionId)
        => _byAffectedTxId.TryGetValue(transactionId, out var op) &&
           op.OperationType != StagedOperationType.Edit;

    private void OnStagedCorrectionsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_isBatchUpdating) return;
        RebuildIndexesAndDisplayRows();
    }

    private void RebuildIndexesAndDisplayRows()
    {
        _byAffectedTxId.Clear();
        _editsByTxId.Clear();

        var flattened = new List<TransactionCorrectionRowViewModel>(StagedCorrections.Count * 2);

        foreach (var item in StagedCorrections)
        {
            // Index primary ID, linked counterpart ID, and any additional affected leg/child IDs.
            _byAffectedTxId[item.TransactionId] = item;

            if (item.LinkedCreditTransactionId.HasValue)
                _byAffectedTxId[item.LinkedCreditTransactionId.Value] = item;

            if (item.AffectedTransactionIds is { Count: > 0 })
            {
                foreach (var affectedId in item.AffectedTransactionIds)
                    _byAffectedTxId[affectedId] = item;
            }

            if (item.OperationType == StagedOperationType.Edit)
                _editsByTxId[item.TransactionId] = item;

            flattened.Add(item);

            if (item.HasSplitPreviewLines && item.SplitPreviewLines != null)
            {
                for (int i = 0; i < item.SplitPreviewLines.Count; i++)
                {
                    var child = item.SplitPreviewLines[i];
                    flattened.Add(new TransactionCorrectionRowViewModel
                    {
                        TransactionId = item.TransactionId,
                        Date = item.Date,
                        ActionSummary = child.LineLabel,
                        OriginalMerchant = child.DescriptionDisplay,
                        NewPayee = child.PayeeDisplay,
                        NewTag = child.TagDisplay,
                        CorrectedDebit = child.Debit,
                        CorrectedCredit = child.Credit,
                        IsChildPreviewRow = true,
                        IsLastChildPreviewRow = (i == item.SplitPreviewLines.Count - 1)
                    });
                }
            }
        }

        DisplayRows.ReplaceAll(flattened);
        OnPropertyChanged(nameof(TotalEditsCount));
        OnPropertyChanged(nameof(FooterSummary));
        OnPropertyChanged(nameof(CanCommit));
    }

    // =============================================================================
    // COMMANDS
    // =============================================================================

    [RelayCommand]
    private async Task CloseAsync()
    {
        if (IsCommitting || IsDiscarding) return;

        IsVisible = false;
        CloseAction?.Invoke();
        await Task.CompletedTask;
    }

    /// <summary>
    /// Discards a specific staged correction and refreshes the ledger so the row reverts visually.
    /// Auto-closes the modal if no staged changes remain.
    /// </summary>
    [RelayCommand]
    private async Task DiscardCorrectionAsync(TransactionCorrectionRowViewModel? correction)
    {
        if (correction == null || IsCommitting || IsDiscarding) return;

        if (!StagedCorrections.Remove(correction)) return;

        IsDiscarding = true;
        try
        {
            Broker.Send(new ToastNotificationMessage("Staged change discarded.", NotificationType.Info));

            if (OnDiscardCompletedAsync != null)
                await OnDiscardCompletedAsync();

            if (StagedCorrections.Count == 0)
            {
                IsVisible = false;
                CloseAction?.Invoke();
            }
        }
        finally
        {
            IsDiscarding = false;
        }
    }

    /// <summary>
    /// Discards every pending staged change, reverts the ledger view, and closes the modal.
    /// </summary>
    [RelayCommand]
    private async Task DiscardAllAsync()
    {
        if (IsCommitting || IsDiscarding || StagedCorrections.Count == 0) return;

        IsDiscarding = true;
        try
        {
            int discardedCount = StagedCorrections.Count;
            StagedCorrections.Clear();

            Broker.Send(new ToastNotificationMessage(
                $"Discarded all {discardedCount} staged change(s).",
                NotificationType.Info));

            if (OnDiscardCompletedAsync != null)
                await OnDiscardCompletedAsync();

            IsVisible = false;
            CloseAction?.Invoke();
        }
        finally
        {
            IsDiscarding = false;
        }
    }

    /// <summary>
    /// Commits all pending staged changes and updates the ledger view.
    /// </summary>
    [RelayCommand]
    private async Task CommitUpdatesAsync()
    {
        if (IsCommitting || IsDiscarding) return;

        if (StagedCorrections.Count == 0)
        {
            Broker.Send(new ToastNotificationMessage("No corrections to commit", NotificationType.Warning));
            return;
        }

        IsCommitting = true;
        OnPropertyChanged(nameof(FooterSummary));
        Broker.Send(new ShowLoadingOverlayMessage("Committing changes..."));

        try
        {
            var pendingItems = StagedCorrections.ToList();
            var editRows = pendingItems.Where(x => x.OperationType == StagedOperationType.Edit).ToList();
            var splitRows = pendingItems.Where(x => x.OperationType == StagedOperationType.Split && x.SplitPreviewLines is { Count: >= 2 }).ToList();
            var transferRows = pendingItems.Where(x => x.OperationType == StagedOperationType.LinkTransfer && x.LinkedCreditTransactionId.HasValue).ToList();

            bool needsTaxonomyLookup = editRows.Count > 0 || splitRows.Count > 0 || transferRows.Count > 0;
            bool taxonomyCreated = false;

            var tagIdsByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var payeeIdsByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            if (needsTaxonomyLookup)
            {
                var neededTagNames = editRows.Select(r => r.NewTag)
                    .Concat(splitRows.SelectMany(r => r.SplitPreviewLines!.Select(p => p.RawTagName)))
                    .Concat(transferRows.Select(r => string.IsNullOrWhiteSpace(r.NewTag) ? "Transfer" : r.NewTag))
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Select(n => n!.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var neededPayeeNames = editRows.Select(r => r.NewPayee)
                    .Concat(splitRows.SelectMany(r => r.SplitPreviewLines!.Select(p => p.RawPayeeName)))
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Select(n => n!.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var tagsTask = neededTagNames.Count > 0
                    ? _masterDataOrchestrator.GetTagIdsByNamesAsync(neededTagNames)
                    : Task.FromResult(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));

                var payeesTask = neededPayeeNames.Count > 0
                    ? _masterDataOrchestrator.GetPayeeIdsByNamesAsync(neededPayeeNames)
                    : Task.FromResult(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase));

                await Task.WhenAll(tagsTask, payeesTask);
                tagIdsByName = tagsTask.Result;
                payeeIdsByName = payeesTask.Result;
            }

            async Task<int?> ResolveTagIdAsync(string? rawName)
            {
                if (string.IsNullOrWhiteSpace(rawName)) return null;
                var name = rawName.Trim();
                if (!tagIdsByName.TryGetValue(name, out int id))
                {
                    id = await _masterDataOrchestrator.GetOrCreateTagAsync(name);
                    tagIdsByName[name] = id;
                    taxonomyCreated = true;
                }
                return id;
            }

            async Task<int?> ResolvePayeeIdAsync(string? rawName)
            {
                if (string.IsNullOrWhiteSpace(rawName)) return null;
                var name = rawName.Trim();
                if (!payeeIdsByName.TryGetValue(name, out int id))
                {
                    var created = await _masterDataOrchestrator.CreatePayeeAsync(new Payee { Name = name });
                    id = created.Id;
                    payeeIdsByName[name] = id;
                    taxonomyCreated = true;
                }
                return id;
            }

            // 1. Build Edit DTOs
            var edits = new List<TransactionCorrectionDTO>(editRows.Count);
            foreach (var row in editRows)
            {
                edits.Add(new TransactionCorrectionDTO
                {
                    TransactionId = row.TransactionId,
                    Date = row.Date,
                    Debit = row.CorrectedDebit,
                    Credit = row.CorrectedCredit,
                    TargetTagId = await ResolveTagIdAsync(row.NewTag),
                    PayeeId = await ResolvePayeeIdAsync(row.NewPayee),
                    ReviewStatus = row.ReviewStatus,
                    Memo = row.NewMemo ?? string.Empty,
                    Source = row.Source,
                    RawDescription = row.RawDescription,
                    IsSplitChild = row.IsSplitChild
                });
            }

            // 2. Build Split Child Entities from pure in-memory previews
            var splits = new List<(int ParentId, List<Transaction> Children)>(splitRows.Count);
            foreach (var splitRow in splitRows)
            {
                var children = new List<Transaction>(splitRow.SplitPreviewLines!.Count);
                foreach (var preview in splitRow.SplitPreviewLines)
                {
                    int? tagId = await ResolveTagIdAsync(preview.RawTagName);
                    int? payeeId = await ResolvePayeeIdAsync(preview.RawPayeeName);

                    var childFlags = ReviewFlags.None;
                    if (!tagId.HasValue) childFlags |= ReviewFlags.MissingTag;
                    if (preview.Credit > 0m && !payeeId.HasValue) childFlags |= ReviewFlags.MissingPayee;

                    children.Add(new Transaction
                    {
                        Description = splitRow.RawDescription,
                        Debit = preview.Debit,
                        Credit = preview.Credit,
                        TagId = tagId,
                        PayeeId = payeeId,
                        ReviewStatus = childFlags,
                        RawAmountText = preview.Debit > 0 ? $"Dr: {preview.Debit:N2}" : $"Cr: {preview.Credit:N2}"
                    });
                }

                splits.Add((splitRow.TransactionId, children));
            }

            // 3. Resolve system "Transfer" tag once for all staged transfer links
            var transfers = new List<(int DebitId, int CreditId, int TransferTagId, string? Memo)>(transferRows.Count);
            foreach (var transferRow in transferRows)
            {
                var tagName = string.IsNullOrWhiteSpace(transferRow.NewTag) ? "Transfer" : transferRow.NewTag.Trim();
                int transferTagId = (await ResolveTagIdAsync(tagName))!.Value;
                transfers.Add((transferRow.TransactionId, transferRow.LinkedCreditTransactionId!.Value, transferTagId, transferRow.NewMemo));
            }

            var request = new StagedBatchRequest
            {
                Edits = edits,
                Splits = splits,
                RevertSplitParentIds = pendingItems
                    .Where(x => x.OperationType == StagedOperationType.RevertSplit)
                    .Select(x => x.TransactionId)
                    .ToList(),
                UnlinkTransferIds = pendingItems
                    .Where(x => x.OperationType == StagedOperationType.UnlinkTransfer)
                    .Select(x => x.TransactionId)
                    .ToList(),
                Transfers = transfers
            };

            await _orchestrator.CommitStagedBatchAsync(request);

            int committedCount = pendingItems.Count;
            StagedCorrections.Clear();

            Broker.Send(new ToastNotificationMessage(
                $"Committed {committedCount} staged change(s) atomically.",
                NotificationType.Success));

            if (OnCommitCompletedAsync != null)
                await OnCommitCompletedAsync(taxonomyCreated);

            IsVisible = false;
            CloseAction?.Invoke();
            await Task.Yield();
        }
        catch (InvalidOperationException)
        {
            // Orchestrator already broadcasted the specific warning toast; keep modal open
        }
        catch (OperationCanceledException)
        {
            // Cancelled; keep staged cart intact
        }
        catch (Exception)
        {
            // Orchestrator already logged and broadcasted CrudErrorMessage
        }
        finally
        {
            IsCommitting = false;
            OnPropertyChanged(nameof(FooterSummary));
            Broker.Send(new HideLoadingOverlayMessage());
        }
    }

    public override void Dispose()
    {
        StagedCorrections.CollectionChanged -= OnStagedCorrectionsCollectionChanged;
        base.Dispose();
        GC.SuppressFinalize(this);
    }
}

// =============================================================================
// SUPPORTING VIEW MODELS
// =============================================================================

/// <summary>
/// Represents a single row in the Staging Review Modal DataGrid.
/// </summary>
public class TransactionCorrectionRowViewModel : ObservableObject
{
    private int _transactionId;
    private DateTime _date;
    private string _originalMerchant = string.Empty;
    private string? _newPayee;
    private string? _newTag;
    private decimal _originalDebit;
    private decimal _correctedDebit;
    private decimal _originalCredit;
    private decimal _correctedCredit;

    public int TransactionId { get => _transactionId; set => SetProperty(ref _transactionId, value); }
    public DateTime Date { get => _date; set => SetProperty(ref _date, value); }
    public string OriginalMerchant { get => _originalMerchant; set => SetProperty(ref _originalMerchant, value); }
    public string? NewPayee { get => _newPayee; set => SetProperty(ref _newPayee, value); }
    public string? NewTag { get => _newTag; set => SetProperty(ref _newTag, value); }
    public decimal OriginalDebit { get => _originalDebit; set => SetProperty(ref _originalDebit, value); }
    public decimal CorrectedDebit { get => _correctedDebit; set => SetProperty(ref _correctedDebit, value); }
    public decimal OriginalCredit { get => _originalCredit; set => SetProperty(ref _originalCredit, value); }
    public decimal CorrectedCredit { get => _correctedCredit; set => SetProperty(ref _correctedCredit, value); }

    public string CorrectedAmountDisplay
    {
        get
        {
            if (CorrectedDebit > 0) return $"-{CorrectedDebit:N2}";
            if (CorrectedCredit > 0) return $"+{CorrectedCredit:N2}";
            return "0.00";
        }
    }

    // =========================================================================
    // UNIFIED STAGING METADATA (Edit, Split, Revert Split, Link & Unlink Transfer)
    // =========================================================================

    public StagedOperationType OperationType { get; set; } = StagedOperationType.Edit;
    public string ActionSummary { get; set; } = "Edit";
    public string Source { get; set; } = string.Empty;
    public string RawDescription { get; set; } = string.Empty;
    public string? NewMemo { get; set; }
    public bool IsSplitChild { get; set; }

    public List<StagedSplitChildPreview>? SplitPreviewLines { get; set; }

    public bool HasSplitPreviewLines =>
        (OperationType == StagedOperationType.Split || OperationType == StagedOperationType.LinkTransfer) &&
        SplitPreviewLines is { Count: > 0 };

    public int? LinkedCreditTransactionId { get; set; }

    /// <summary>
    /// All transaction IDs affected by a multi-row operation (e.g., TransferParent + all legs,
    /// or SplitParent + all children) so O(1) conflict checks and draft stripes cover every row.
    /// </summary>
    public List<int>? AffectedTransactionIds { get; set; }

    public ReviewFlags ReviewStatus { get; set; } = ReviewFlags.None;
    public bool IsChildPreviewRow { get; init; }
    public bool IsLastChildPreviewRow { get; init; }
    public string DateDisplay => IsChildPreviewRow ? string.Empty : Date.ToString("dd-MMM-yyyy");
}

/// <summary>
/// Display & deferred-commit payload for a child split line rendered inside the Staging Modal.
/// </summary>

public sealed class StagedSplitChildPreview
{
    public int LineNumber { get; init; }
    public string? LabelOverride { get; init; }
    public string LineLabel => LabelOverride ?? $"↳ Split #{LineNumber}";
    public string DescriptionDisplay { get; init; } = string.Empty;
    public string? RawPayeeName { get; init; }
    public string? RawTagName { get; init; }
    public string PayeeDisplay { get; init; } = "—";
    public string TagDisplay { get; init; } = "—";
    public decimal Debit { get; set; }
    public decimal Credit { get; set; }
}