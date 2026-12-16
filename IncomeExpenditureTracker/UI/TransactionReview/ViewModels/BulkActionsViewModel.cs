using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IncomeExpenditureTracker.Services.Messaging;
using IncomeExpenditureTracker.UI.Shared;
using IncomeExpenditureTracker.Models;

namespace IncomeExpenditureTracker.UI.TransactionReview;

/// <summary>
/// Owns Zone 4A (Floating Bulk Actions Modal & Transfer Linking).
/// Enforces conflict guards so bulk edits never overwrite Split Parents, Critical Error rows,
/// Linked Transfer tags, or rows with pending Split/Transfer operations.
/// </summary>
public partial class BulkActionsViewModel : ObservableObject, IDisposable
{
    private readonly IApplicationBroker _broker;
    private readonly Func<IReadOnlyList<TransactionRowViewModel>> _getSelectedRows;
    private readonly Func<int, bool> _hasConflictingStagedOp;
    private readonly Func<int, bool> _hasAnyStagedOp;
    private readonly Action<IReadOnlyList<TransactionRowViewModel>, string?, string?> _onStageBulkEdit;
    private readonly Action<TransactionRowViewModel, TransactionRowViewModel, string, string?> _onStageLinkTransfer;
    private readonly Action _onCancelSelection;

    // Shared AutoCompleteBox lists provided by the parent coordinator
    public ObservableCollection<string> AvailableTags { get; }
    public ObservableCollection<string> AvailablePayees { get; }

    // =========================================================================
    // SELECTION COUNTERS & MODAL VISIBILITY
    // =========================================================================

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedTransactions))]
    [NotifyPropertyChangedFor(nameof(SelectedCountText))]
    [NotifyPropertyChangedFor(nameof(CanLinkTransfer))]
    [NotifyPropertyChangedFor(nameof(CanOpenBulkActions))]
    [NotifyPropertyChangedFor(nameof(BulkActionsButtonText))]
    [NotifyPropertyChangedFor(nameof(CanApplyBulkChanges))]
    private int _selectedCount = 0;

    public bool HasSelectedTransactions => SelectedCount > 0;
    public string SelectedCountText => $"{SelectedCount} {(SelectedCount == 1 ? "Transaction" : "Transactions")} Selected";
    public bool CanLinkTransfer => SelectedCount == 2;
    public bool CanOpenBulkActions => SelectedCount >= 2;
    public string BulkActionsButtonText => SelectedCount >= 2 ? $"Bulk Actions ({SelectedCount})" : "Bulk Actions";

    [ObservableProperty] private bool _isBulkActionsModalVisible = false;
    [ObservableProperty] private string _bulkTag = string.Empty;
    [ObservableProperty] private string _bulkPayee = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBulkTagError))]
    private string? _bulkTagError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBulkPayeeError))]
    private string? _bulkPayeeError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasConflictWarning))]
    private string? _conflictWarningText;

    public bool HasBulkTagError => !string.IsNullOrEmpty(BulkTagError);
    public bool HasBulkPayeeError => !string.IsNullOrEmpty(BulkPayeeError);
    public bool HasConflictWarning => !string.IsNullOrEmpty(ConflictWarningText);

    public bool CanApplyBulkChanges =>
        HasSelectedTransactions &&
        !HasBulkTagError &&
        !HasBulkPayeeError &&
        (!string.IsNullOrWhiteSpace(BulkTag) || !string.IsNullOrWhiteSpace(BulkPayee));

    // Inline Transfer Link configuration step (shown after validating 2 selected rows)
    [ObservableProperty] private bool _isTransferConfigMode = false;
    [ObservableProperty] private string _transferTag = string.Empty;
    [ObservableProperty] private string _transferMemo = string.Empty;
    [ObservableProperty] private string _transferPairSummary = string.Empty;

    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasTransferTagError))] private string? _transferTagError;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasTransferMemoError))] private string? _transferMemoError;

    public bool HasTransferTagError => !string.IsNullOrEmpty(TransferTagError);
    public bool HasTransferMemoError => !string.IsNullOrEmpty(TransferMemoError);
    public bool CanConfirmTransferLink => !HasTransferTagError && !HasTransferMemoError;

    private TransactionRowViewModel? _pendingDebitLeg;
    private TransactionRowViewModel? _pendingCreditLeg;

    partial void OnTransferTagChanged(string value) => ValidateTransferInputs();
    partial void OnTransferMemoChanged(string value) => ValidateTransferInputs();

    private bool ValidateTransferInputs()
    {
        var tagRes = InputValidator.ValidateTaxonomyName(TransferTag, "Tag", isRequired: false);
        var memoRes = InputValidator.ValidateText(TransferMemo, "Memo", isRequired: false, maxLength: 300, allowNewlines: true);

        TransferTagError = tagRes.ErrorMessage;
        TransferMemoError = memoRes.ErrorMessage;
        OnPropertyChanged(nameof(CanConfirmTransferLink));
        return tagRes.IsValid && memoRes.IsValid;
    }

    // =========================================================================
    // CONSTRUCTOR
    // =========================================================================

    public BulkActionsViewModel(
        IApplicationBroker broker,
        ObservableCollection<string> availableTags,
        ObservableCollection<string> availablePayees,
        Func<IReadOnlyList<TransactionRowViewModel>> getSelectedRows,
        Func<int, bool> hasConflictingStagedOp,
        Func<int, bool> hasAnyStagedOp,
        Action<IReadOnlyList<TransactionRowViewModel>, string?, string?> onStageBulkEdit,
        Action<TransactionRowViewModel, TransactionRowViewModel, string, string?> onStageLinkTransfer,
        Action onCancelSelection)
    {
        _broker = broker ?? throw new ArgumentNullException(nameof(broker));
        AvailableTags = availableTags ?? throw new ArgumentNullException(nameof(availableTags));
        AvailablePayees = availablePayees ?? throw new ArgumentNullException(nameof(availablePayees));
        _getSelectedRows = getSelectedRows ?? throw new ArgumentNullException(nameof(getSelectedRows));
        _hasConflictingStagedOp = hasConflictingStagedOp ?? throw new ArgumentNullException(nameof(hasConflictingStagedOp));
        _hasAnyStagedOp = hasAnyStagedOp ?? throw new ArgumentNullException(nameof(hasAnyStagedOp));
        _onStageBulkEdit = onStageBulkEdit ?? throw new ArgumentNullException(nameof(onStageBulkEdit));
        _onStageLinkTransfer = onStageLinkTransfer ?? throw new ArgumentNullException(nameof(onStageLinkTransfer));
        _onCancelSelection = onCancelSelection ?? throw new ArgumentNullException(nameof(onCancelSelection));
    }

    public void UpdateSelectionCount(int count)
    {
        SelectedCount = count;
        if (IsBulkActionsModalVisible)
            RefreshConflictWarning();
    }

    public void ResetInputsAndClose()
    {
        IsTransferConfigMode = false;
        TransferTag = string.Empty;
        TransferMemo = string.Empty;
        TransferPairSummary = string.Empty;
        TransferTagError = null;
        TransferMemoError = null;
        _pendingDebitLeg = null;
        _pendingCreditLeg = null;
        ConflictWarningText = null;
        IsBulkActionsModalVisible = false;
    }

    public void Dispose()
    {
        ResetInputsAndClose();
        GC.SuppressFinalize(this);
    }

    // =========================================================================
    // VALIDATION & CONFLICT PREVIEW
    // =========================================================================

    partial void OnBulkTagChanged(string value)
    {
        ValidateBulkInputs();
        RefreshConflictWarning();
    }

    partial void OnBulkPayeeChanged(string value)
    {
        ValidateBulkInputs();
        RefreshConflictWarning();
    }

    private bool ValidateBulkInputs()
    {
        var tagResult = InputValidator.ValidateTaxonomyName(BulkTag, "Tag", isRequired: false);
        var payeeResult = InputValidator.ValidateTaxonomyName(BulkPayee, "Payee", isRequired: false);

        BulkTagError = tagResult.ErrorMessage;
        BulkPayeeError = payeeResult.ErrorMessage;
        OnPropertyChanged(nameof(CanApplyBulkChanges));

        return tagResult.IsValid && payeeResult.IsValid;
    }

    /// <summary>
    /// Scans the currently checked rows and builds a plain-English warning banner if any
    /// protected rows will be skipped during a Bulk Edit.
    /// </summary>
    private void RefreshConflictWarning()
    {
        var selectedRows = _getSelectedRows();
        if (selectedRows.Count == 0)
        {
            ConflictWarningText = null;
            return;
        }

        bool editingTag = !string.IsNullOrWhiteSpace(BulkTag);
        bool editingPayee = !string.IsNullOrWhiteSpace(BulkPayee);

        int blockedCount = 0;
        int transferTagLockedCount = 0;

        foreach (var row in selectedRows)
        {
            if (IsHardBlockedFromBulkEdit(row))
            {
                blockedCount++;
            }
            else if (row.IsTransfer && editingTag)
            {
                // Linked Transfers keep their "Transfer" tag locked; if only Tag is edited, the row is skipped.
                transferTagLockedCount++;
            }
        }

        var messages = new List<string>();
        if (blockedCount > 0)
        {
            messages.Add($"{blockedCount} row(s) are protected (Split Parent, Critical Error, or have a pending Split/Transfer) and will be skipped.");
        }

        if (transferTagLockedCount > 0)
        {
            messages.Add(editingPayee
                ? $"{transferTagLockedCount} linked transfer(s) will update Payee only (Transfer tag stays locked)."
                : $"{transferTagLockedCount} linked transfer(s) will be skipped because their Transfer tag is locked.");
        }

        ConflictWarningText = messages.Count > 0 ? string.Join(" ", messages) : null;
    }

    private bool IsHardBlockedFromBulkEdit(TransactionRowViewModel row)
    {
        return row.IsSplitParent ||
               row.HasCriticalError ||
               _hasConflictingStagedOp(row.Id);
    }

    // =========================================================================
    // COMMANDS
    // =========================================================================

    [RelayCommand]
    private void OpenBulkActionsModal()
    {
        if (!CanOpenBulkActions) return;
        RefreshConflictWarning();
        IsBulkActionsModalVisible = true;
    }

    [RelayCommand]
    private void CloseBulkActionsModal()
    {
        IsTransferConfigMode = false;
        IsBulkActionsModalVisible = false;
    }

    [RelayCommand]
    private void CancelSelection()
    {
        ResetInputsAndClose();
        _onCancelSelection();
    }

    [RelayCommand]
    private void ApplyBulkChanges()
    {
        var selectedRows = _getSelectedRows();
        if (selectedRows.Count == 0) return;
        if (!ValidateBulkInputs()) return;

        string? newTag = string.IsNullOrWhiteSpace(BulkTag) ? null : BulkTag.Trim();
        string? newPayee = string.IsNullOrWhiteSpace(BulkPayee) ? null : BulkPayee.Trim();

        if (newTag == null && newPayee == null)
        {
            _broker.Send(new ToastNotificationMessage("Enter a Tag or Payee to apply in bulk.", NotificationType.Warning));
            return;
        }

        // Filter out protected rows so bulk actions never silently corrupt splits, transfers, or critical rows.
        var eligibleRows = new List<TransactionRowViewModel>(selectedRows.Count);
        int skippedCount = 0;

        foreach (var row in selectedRows)
        {
            if (IsHardBlockedFromBulkEdit(row))
            {
                skippedCount++;
                continue;
            }

            // Linked transfers cannot have their Tag overwritten; skip if the user only entered a Tag.
            if (row.IsTransfer && newPayee == null)
            {
                skippedCount++;
                continue;
            }

            eligibleRows.Add(row);
        }

        if (eligibleRows.Count == 0)
        {
            _broker.Send(new ToastNotificationMessage(
                "None of the selected rows are eligible for this bulk edit (check for Split Parents, Critical Errors, Transfers, or Staged actions).",
                NotificationType.Warning));
            return;
        }

        _onStageBulkEdit(eligibleRows, newTag, newPayee);

        var toast = skippedCount > 0
            ? $"Staged bulk changes for {eligibleRows.Count} row(s) ({skippedCount} protected row(s) skipped)."
            : $"Staged bulk changes for {eligibleRows.Count} transaction(s).";

        _broker.Send(new ToastNotificationMessage(toast, NotificationType.Success));

        ResetInputsAndClose();
        _onCancelSelection();
    }

    /// <summary>
    /// Validates two checked rows and stages a Transfer Link purely in memory.
    /// The system "Transfer" tag is resolved/created strictly at Commit time.
    /// </summary>
    [RelayCommand]
    private void LinkAsTransfer()
    {
        var selectedTxns = _getSelectedRows();
        if (selectedTxns.Count != 2) return;

        var tx1 = selectedTxns[0];
        var tx2 = selectedTxns[1];

        // Identify the single-sided Debit leg and single-sided Credit leg
        var debitTx = (tx1.Debit > 0m && tx1.Credit == 0m)
            ? tx1
            : ((tx2.Debit > 0m && tx2.Credit == 0m) ? tx2 : null);

        var creditTx = (tx1.Credit > 0m && tx1.Debit == 0m)
            ? tx1
            : ((tx2.Credit > 0m && tx2.Debit == 0m) ? tx2 : null);

        if (debitTx == null || creditTx == null || debitTx.Id == creditTx.Id)
        {
            _broker.Send(new ToastNotificationMessage(
                "Select one single-sided Debit transaction and one single-sided Credit transaction to link.",
                NotificationType.Warning));
            return;
        }

        if (debitTx.AccountId == creditTx.AccountId)
        {
            _broker.Send(new ToastNotificationMessage(
                "Cannot link two transactions from the same account as a transfer.",
                NotificationType.Warning));
            return;
        }

        if (debitTx.IsTransfer || creditTx.IsTransfer)
        {
            _broker.Send(new ToastNotificationMessage(
                "One or both transactions are already linked as a transfer.",
                NotificationType.Warning));
            return;
        }

        if (debitTx.IsSplitParent || creditTx.IsSplitParent || debitTx.IsSplitChild || creditTx.IsSplitChild)
        {
            _broker.Send(new ToastNotificationMessage(
                "Cannot link a split transaction as a transfer.",
                NotificationType.Warning));
            return;
        }

        if (debitTx.HasCriticalError || creditTx.HasCriticalError)
        {
            _broker.Send(new ToastNotificationMessage(
                "Cannot link a transaction with critical errors. Fix the errors and commit first.",
                NotificationType.Warning));
            return;
        }

        if (_hasAnyStagedOp(debitTx.Id) || _hasAnyStagedOp(creditTx.Id))
        {
            _broker.Send(new ToastNotificationMessage(
                "One or both rows already have pending staged changes. Commit or discard them before linking.",
                NotificationType.Warning));
            return;
        }

        if (debitTx.Debit != creditTx.Credit)
        {
            _broker.Send(new ToastNotificationMessage(
                $"Transfer amounts must match exactly (Debit: {debitTx.Debit:N2} vs Credit: {creditTx.Credit:N2}).",
                NotificationType.Warning));
            return;
        }

        // _onStageLinkTransfer(debitTx, creditTx, TransferTag, TransferMemo);

        _pendingDebitLeg = debitTx;
        _pendingCreditLeg = creditTx;
        TransferTag = string.Empty;
        TransferMemo = string.Empty;
        TransferTagError = null;
        TransferMemoError = null;
        TransferPairSummary = $"{debitTx.AccountName} → {creditTx.AccountName} ({debitTx.Debit:N2})";
        IsTransferConfigMode = true;

        // _broker.Send(new ToastNotificationMessage("Transfer link staged. Click 'Review Edits' to commit.", NotificationType.Success));

        // ResetInputsAndClose();
        // _onCancelSelection();
    }

    [RelayCommand]
    private void BackFromTransferConfig()
    {
        IsTransferConfigMode = false;
        _pendingDebitLeg = null;
        _pendingCreditLeg = null;
    }

    [RelayCommand]
    private void ConfirmLinkTransfer()
    {
        if (_pendingDebitLeg == null || _pendingCreditLeg == null) return;
        if (!ValidateTransferInputs()) return;

        // Fall back to "Transfer" if the user leaves the Tag blank.
        var effectiveTag = string.IsNullOrWhiteSpace(TransferTag) ? "Transfer" : TransferTag.Trim();
        var effectiveMemo = string.IsNullOrWhiteSpace(TransferMemo) ? null : TransferMemo.Trim();

        _onStageLinkTransfer(_pendingDebitLeg, _pendingCreditLeg, effectiveTag, effectiveMemo);
        _broker.Send(new ToastNotificationMessage("Transfer link staged. Click 'Review Edits' to commit.", NotificationType.Success));

        ResetInputsAndClose();
        _onCancelSelection();
    }
}