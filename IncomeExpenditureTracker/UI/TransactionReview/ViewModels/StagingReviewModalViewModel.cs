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
/// This is "The Checkout Cart" for transaction corrections.
/// </summary>
public partial class StagingReviewModalViewModel : ViewModelBase
{
    private readonly ITransactionReviewOrchestrator _orchestrator;
    private readonly IMasterDataOrchestrator _masterDataOrchestrator;

    // =============================================================================
    // MODAL VISIBILITY & CONTROL
    // =============================================================================

    /// <summary>
    /// Controls the visibility of the modal overlay.
    /// Bound to the IsVisible property of the modal in the View.
    /// </summary>
    [ObservableProperty]
    private bool _isVisible = false;

    /// <summary>
    /// Guards against duplicate submissions while a batch commit is in flight.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCommit))]
    private bool _isCommitting = false;

    /// <summary>
    /// Flattened view of StagedCorrections + any Split/Transfer child preview lines.
    /// Bound to the Staging Modal DataGrid instead of RowDetailsTemplate to eliminate empty ghost rows.
    /// </summary>
    public ObservableCollection<TransactionCorrectionRowViewModel> DisplayRows { get; } = new();

    // =============================================================================
    // STAGED CORRECTIONS DATA
    // =============================================================================

    /// <summary>
    /// Collection of staged transaction corrections to be reviewed and committed.
    /// Each item represents a delta (original vs. corrected) or a staged Split/RevertSplit/Transfer action.
    /// </summary>
    public ObservableCollection<TransactionCorrectionRowViewModel> StagedCorrections { get; } = new();

    /// <summary>Total count of staged edits shown in the header badge and footer summary.</summary>
    public int TotalEditsCount => StagedCorrections.Count;

    /// <summary>Controls whether the Commit and Discard buttons are enabled.</summary>
    public bool CanCommit => TotalEditsCount > 0 && !IsCommitting;

    /// <summary>Computed summary text for the footer.</summary>
    public string FooterSummary => IsCommitting
        ? $"Committing {TotalEditsCount} staged changes..."
        : $"Total Edits: {TotalEditsCount} | Ready to Commit";

    /// <summary>Callback invoked to hide the embedded overlay in TransactionReviewViewModel.</summary>
    public Action? CloseAction { get; set; }

    /// <summary>
    /// Callback invoked after a successful commit.
    /// The bool argument is true only when a new Tag or Payee was created during commit,
    /// allowing the parent ledger to skip reloading all 5 MasterData tables when unnecessary.
    /// </summary>
    public Func<bool, Task>? OnCommitCompletedAsync { get; set; }

    /// <summary>
    /// Callback invoked after discarding one or all staged changes so the ledger reverts in-memory row values.
    /// </summary>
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

        // Keep footer count and commit availability synced whenever the parent ViewModel adds/removes rows
        StagedCorrections.CollectionChanged += OnStagedCorrectionsCollectionChanged;
    }

    private void OnStagedCorrectionsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RebuildDisplayRows();
        OnPropertyChanged(nameof(TotalEditsCount));
        OnPropertyChanged(nameof(FooterSummary));
        OnPropertyChanged(nameof(CanCommit));
    }

    private void RebuildDisplayRows()
    {
        DisplayRows.Clear();

        foreach (var item in StagedCorrections)
        {
            DisplayRows.Add(item);

            if (item.HasSplitPreviewLines && item.SplitPreviewLines != null)
            {
                for (int i = 0; i < item.SplitPreviewLines.Count; i++)
                {
                    var child = item.SplitPreviewLines[i];
                    DisplayRows.Add(new TransactionCorrectionRowViewModel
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
    }

    // =============================================================================
    // SINGLE-OP-PER-ROW GUARD HELPERS
    // =============================================================================

    /// <summary>True if the row already has ANY staged operation (Edit, Split, RevertSplit, Link/Unlink Transfer).</summary>
    public bool HasAnyStagedOperation(int transactionId)
    {
        return StagedCorrections.Any(c =>
            c.TransactionId == transactionId ||
            c.LinkedCreditTransactionId == transactionId);
    }

    /// <summary>
    /// True if the row has a structural staged operation (Split, RevertSplit, LinkTransfer, UnlinkTransfer)
    /// that must not be silently overwritten by a Bulk Edit.
    /// </summary>
    public bool HasConflictingStagedOperation(int transactionId)
    {
        return StagedCorrections.Any(c =>
            c.OperationType != StagedOperationType.Edit &&
            (c.TransactionId == transactionId || c.LinkedCreditTransactionId == transactionId));
    }

    // =============================================================================
    // COMMANDS
    // =============================================================================

    [RelayCommand]
    private async Task CloseAsync()
    {
        if (IsCommitting) return;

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
        if (correction == null || IsCommitting) return;

        StagedCorrections.Remove(correction);
        Broker.Send(new ToastNotificationMessage("Staged change discarded.", NotificationType.Info));

        if (OnDiscardCompletedAsync != null)
        {
            await OnDiscardCompletedAsync();
        }

        if (StagedCorrections.Count == 0)
        {
            IsVisible = false;
            CloseAction?.Invoke();
        }
    }

    /// <summary>
    /// Discards every pending staged change, reverts the ledger view, and closes the modal.
    /// </summary>
    [RelayCommand]
    private async Task DiscardAllAsync()
    {
        if (IsCommitting || StagedCorrections.Count == 0) return;

        int discardedCount = StagedCorrections.Count;
        StagedCorrections.Clear();

        Broker.Send(new ToastNotificationMessage(
            $"Discarded all {discardedCount} staged change(s).",
            NotificationType.Info));

        if (OnDiscardCompletedAsync != null)
        {
            await OnDiscardCompletedAsync();
        }

        IsVisible = false;
        CloseAction?.Invoke();
    }

    /// <summary>
    /// Commits all staged operations (Edits, Splits, Revert Splits, Unlink Transfers, and Transfer Links)
    /// inside a single atomic SQLite transaction via CommitStagedBatchAsync.
    /// Resolves/creates any new Tags or Payees right here so Discarding never leaves orphaned records.
    /// </summary>
    [RelayCommand]
    private async Task CommitUpdatesAsync()
    {
        if (IsCommitting) return;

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
                var tagsTask = _masterDataOrchestrator.GetAllTagsAsync();
                var payeesTask = _masterDataOrchestrator.GetAllPayeesAsync();
                await Task.WhenAll(tagsTask, payeesTask);

                tagIdsByName = tagsTask.Result
                    .GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

                payeeIdsByName = payeesTask.Result
                    .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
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
                    TransactionId = (int)row.TransactionId,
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

                splits.Add(((int)splitRow.TransactionId, children));
            }

            // 3. Resolve system "Transfer" tag once for all staged transfer links
            var transfers = new List<(int DebitId, int CreditId, int TransferTagId, string? Memo)>(transferRows.Count);
            foreach (var transferRow in transferRows)
            {
                var tagName = string.IsNullOrWhiteSpace(transferRow.NewTag) ? "Transfer" : transferRow.NewTag.Trim();
                int transferTagId = (await ResolveTagIdAsync(tagName))!.Value;
                transfers.Add(((int)transferRow.TransactionId, transferRow.LinkedCreditTransactionId!.Value, transferTagId, transferRow.NewMemo));
            }

            var request = new StagedBatchRequest
            {
                Edits = edits,
                Splits = splits,
                RevertSplitParentIds = pendingItems
                    .Where(x => x.OperationType == StagedOperationType.RevertSplit)
                    .Select(x => (int)x.TransactionId)
                    .ToList(),
                UnlinkTransferIds = pendingItems
                    .Where(x => x.OperationType == StagedOperationType.UnlinkTransfer)
                    .Select(x => (int)x.TransactionId)
                    .ToList(),
                Transfers = transfers
            };

            // Single all-or-nothing SQLite transaction
            await _orchestrator.CommitStagedBatchAsync(request);

            int committedCount = pendingItems.Count;
            StagedCorrections.Clear();

            Broker.Send(new ToastNotificationMessage(
                $"Committed {committedCount} staged change(s) atomically.",
                NotificationType.Success));

            if (OnCommitCompletedAsync != null)
            {
                await OnCommitCompletedAsync(taxonomyCreated);
            }

            IsVisible = false;
            CloseAction?.Invoke();
            await Task.Yield();
        }
        catch (InvalidOperationException)
        {
            // Orchestrator already broadcasted the specific warning toast; keep modal open for user correction
        }
        catch (OperationCanceledException)
        {
            // Cancelled; keep staged cart intact
        }
        catch (Exception)
        {
            // Orchestrator already logged and broadcasted CrudErrorMessage; keep modal open for retry without double-toasting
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
    private long _transactionId;
    private DateTime _date;
    private string _originalMerchant = string.Empty;
    private string? _newPayee;
    private string? _newTag;
    private decimal _originalDebit;
    private decimal _correctedDebit;
    private decimal _originalCredit;
    private decimal _correctedCredit;

    public long TransactionId { get => _transactionId; set => SetProperty(ref _transactionId, value); }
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

    /// <summary>Human-readable summary shown in the Staging Modal (e.g., "Split into 3 lines").</summary>
    public string ActionSummary { get; set; } = "Edit";

    /// <summary>Sanitized source string used for retroactive payee/tag sweeps.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>Raw bank description used for background tag rule learning and split child descriptions.</summary>
    public string RawDescription { get; set; } = string.Empty;

    /// <summary>Persisted Memo edit for standard Edit operations.</summary>
    public string? NewMemo { get; set; }

    /// <summary>True when editing a child row of a split transaction (prevents retroactive sweeps & AI learning).</summary>
    public bool IsSplitChild { get; set; }

    /// <summary>Human-readable & raw child split lines shown beneath the parent row in the Staging Modal.</summary>
    public List<StagedSplitChildPreview>? SplitPreviewLines { get; set; }

    /// <summary>Controls visibility of the nested split breakdown inside DataGrid.RowDetailsTemplate.</summary>
    public bool HasSplitPreviewLines =>
        (OperationType == StagedOperationType.Split || OperationType == StagedOperationType.LinkTransfer) &&
        SplitPreviewLines is { Count: > 0 };

    /// <summary>Counterpart transaction ID when OperationType == LinkTransfer or UnlinkTransfer.</summary>
    public int? LinkedCreditTransactionId { get; set; }

    /// <summary>Updated ReviewStatus flags for immediate visual preview in the ledger.</summary>
    public ReviewFlags ReviewStatus { get; set; } = ReviewFlags.None;

    /// <summary>True for flattened Split/Transfer child preview lines in the Staging Modal.</summary>
    public bool IsChildPreviewRow { get; init; }

    /// <summary>True on the final preview line of a Split/Transfer so the Indigo L-border closes cleanly.</summary>
    public bool IsLastChildPreviewRow { get; init; }

    /// <summary>Hides repeating dates on indented child preview rows.</summary>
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
