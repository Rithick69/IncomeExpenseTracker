using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Messaging;
using IncomeExpenditureTracker.UI.Shared;

namespace IncomeExpenditureTracker.UI.TransactionReview;

/// <summary>
/// Owns Zone 3 (Right Slide-In Edit Panel) with a strict 2-tab state machine:
///   Tab 0 = Details (edit Date, Debit/Credit, Payee, Tag, Memo)
///   Tab 1 = Split   (divide a clean, unmodified transaction into 2+ child rows)
/// Enforces hard mutual exclusion so core edits and split allocations can never drift out of sync.
/// </summary>
public partial class TransactionEditPanelViewModel : ObservableObject, IDisposable
{
    private readonly IApplicationBroker _broker;
    private readonly Func<int, bool> _hasPendingStagedOp;
    private readonly Action<TransactionRowViewModel, decimal, decimal> _onStageEdit;
    private readonly Action<TransactionRowViewModel, List<StagedSplitChildPreview>> _onStageSplit;
    private readonly Action<TransactionRowViewModel> _onStageRevertSplit;
    private readonly Action<TransactionRowViewModel> _onStageUnlinkTransfer;

    // Snapshot of the row's original values when the panel opened, used to detect unsaved dirty edits.
    private DateTime _initialDate;
    private string _initialDebitText = "0.00";
    private string _initialCreditText = "0.00";
    private string _initialPayee = string.Empty;
    private string _initialTag = string.Empty;
    private string _initialMemo = string.Empty;

    // Shared AutoCompleteBox lists provided by the parent coordinator
    public ObservableCollection<string> AvailablePayees { get; }
    public ObservableCollection<string> AvailableTags { get; }

    // =========================================================================
    // PANEL VISIBILITY & TAB STATE MACHINE
    // =========================================================================

    [ObservableProperty] private bool _isPanelVisible = false;
    [ObservableProperty] private TransactionRowViewModel? _selectedTransaction = null;

    /// <summary>0 = Details Tab, 1 = Split Tab.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSplitMode))]
    [NotifyPropertyChangedFor(nameof(CanExecutePrimaryPanelAction))]
    private int _selectedTabIndex = 0;

    public bool IsSplitMode => SelectedTabIndex == 1;

    // =========================================================================
    // DETAILS TAB FIELDS & VALIDATION
    // =========================================================================

    [ObservableProperty] private DateTimeOffset? _editDate = DateTimeOffset.Now;
    [ObservableProperty] private string _editDebitText = "0.00";
    [ObservableProperty] private string _editCreditText = "0.00";
    [ObservableProperty] private string _editPayee = string.Empty;
    [ObservableProperty] private string _editTag = string.Empty;
    [ObservableProperty] private string _editMemo = string.Empty;
    [ObservableProperty] private string _rawAmountText = string.Empty;

    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasEditDateError))] private string? _editDateError;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasEditDebitError))] private string? _editDebitError;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasEditCreditError))] private string? _editCreditError;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasEditAmountPairError))] private string? _editAmountPairError;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasEditPayeeError))] private string? _editPayeeError;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasEditTagError))] private string? _editTagError;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasEditMemoError))] private string? _editMemoError;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(CanExecutePrimaryPanelAction))] private bool _canStageUpdates = false;

    public bool HasEditDateError => !string.IsNullOrEmpty(EditDateError);
    public bool HasEditDebitError => !string.IsNullOrEmpty(EditDebitError);
    public bool HasEditCreditError => !string.IsNullOrEmpty(EditCreditError);
    public bool HasEditAmountPairError => !string.IsNullOrEmpty(EditAmountPairError);
    public bool HasEditPayeeError => !string.IsNullOrEmpty(EditPayeeError);
    public bool HasEditTagError => !string.IsNullOrEmpty(EditTagError);
    public bool HasEditMemoError => !string.IsNullOrEmpty(EditMemoError);

    // =========================================================================
    // STRUCTURAL LOCKS & HARD MUTUAL-EXCLUSION GATES
    // =========================================================================

    /// <summary>Date is locked on split families so parent and children stay on the same date.</summary>
    public bool CanEditDate =>
        SelectedTransaction != null && !SelectedTransaction.IsSplitParent && !SelectedTransaction.IsSplitChild;

    /// <summary>Debit/Credit are locked on split families AND linked transfers.</summary>
    public bool CanEditAmounts =>
        SelectedTransaction != null &&
        !SelectedTransaction.IsSplitParent &&
        !SelectedTransaction.IsSplitChild &&
        !SelectedTransaction.IsTransfer;

    /// <summary>Tag is locked on linked transfers so it stays "Transfer" for accurate expense reports.</summary>
    public bool CanEditTag =>
        SelectedTransaction != null && !SelectedTransaction.IsTransfer;

    public bool ShowSplitAmountLockNotice =>
        SelectedTransaction != null && (SelectedTransaction.IsSplitParent || SelectedTransaction.IsSplitChild);

    public bool ShowTransferLockNotice =>
        SelectedTransaction != null && SelectedTransaction.IsTransfer;

    public bool CanRevertSplit =>
        SelectedTransaction != null && (SelectedTransaction.IsSplitParent || SelectedTransaction.IsSplitChild);

    public bool CanUnlinkTransfer =>
        SelectedTransaction != null && SelectedTransaction.IsTransfer;

    /// <summary>
    /// Allows adding a new split line only when unallocated funds remain (Remaining > 0).
    /// Prevents adding redundant 0.00 lines once 100% of the transaction is already allocated.
    /// </summary>
    public bool CanAddSplitLine => SplitTransactions.Count == 0 || SplitRemainingAmount > 0.00m;

    /// <summary>True if the user has typed any unsaved change on the Details tab.</summary>
    public bool HasUnsavedDetailsChanges =>
        SelectedTransaction != null &&
        ((EditDate.HasValue && EditDate.Value.Date != _initialDate.Date) ||
         !string.Equals(EditDebitText, _initialDebitText, StringComparison.Ordinal) ||
         !string.Equals(EditCreditText, _initialCreditText, StringComparison.Ordinal) ||
         !string.Equals(EditPayee ?? string.Empty, _initialPayee, StringComparison.Ordinal) ||
         !string.Equals(EditTag ?? string.Empty, _initialTag, StringComparison.Ordinal) ||
         !string.Equals(EditMemo ?? string.Empty, _initialMemo, StringComparison.Ordinal));

    /// <summary>
    /// Explains why the Split tab is currently locked (null when splitting is allowed).
    /// Bound directly to the Split TabItem's ToolTip.
    /// </summary>
    public string? SplitTabDisabledReason
    {
        get
        {
            if (SelectedTransaction == null) return "Select a transaction first.";
            if (SelectedTransaction.IsSplitParent) return "Already split. Stage a Revert Split first.";
            if (SelectedTransaction.IsSplitChild) return "Cannot split a child split transaction.";
            if (SelectedTransaction.IsTransfer) return "Cannot split a linked transfer. Unlink it first.";
            if (SelectedTransaction.HasCriticalError) return "Fix critical errors (Date/Amount) and commit before splitting.";

            bool hasValidSingleAmount =
                (SelectedTransaction.Debit > 0m && SelectedTransaction.Credit == 0m) ||
                (SelectedTransaction.Credit > 0m && SelectedTransaction.Debit == 0m);

            if (!hasValidSingleAmount) return "Transaction must have a single positive Debit or Credit amount to split.";
            if (HasUnsavedDetailsChanges) return "Stage or cancel your Details edits before switching to Split.";
            if (_hasPendingStagedOp(SelectedTransaction.Id)) return "This row already has a staged change. Commit or discard it before splitting.";

            return null;
        }
    }

    /// <summary>Hard gate: Split tab is only enabled when zero conflicts or unsaved Details edits exist.</summary>
    public bool CanSwitchToSplitTab => SplitTabDisabledReason == null;

    // =========================================================================
    // SPLIT TAB LINES & LIVE ALLOCATION SUMMARY
    // =========================================================================

    public ObservableCollection<SplitLineViewModel> SplitTransactions { get; } = new();

    [ObservableProperty] private decimal _splitTargetAmount = 0m;
    [ObservableProperty] private decimal _splitAllocatedAmount = 0m;
    [ObservableProperty] private decimal _splitRemainingAmount = 0m;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanExecutePrimaryPanelAction))]
    private bool _canCommitSplit = false;

    [ObservableProperty]
    private IBrush _splitStatusColor = ThemeBrushHelper.Resolve("TextSecondary", Brushes.Gray);

    /// <summary>Drives the single sticky primary footer button ("Stage Updates" on Details, "Stage Split" on Split).</summary>
    public bool CanExecutePrimaryPanelAction => IsSplitMode ? CanCommitSplit : CanStageUpdates;

    // =========================================================================
    // CONSTRUCTOR
    // =========================================================================

    public TransactionEditPanelViewModel(
        IApplicationBroker broker,
        ObservableCollection<string> availablePayees,
        ObservableCollection<string> availableTags,
        Func<int, bool> hasPendingStagedOp,
        Action<TransactionRowViewModel, decimal, decimal> onStageEdit,
        Action<TransactionRowViewModel, List<StagedSplitChildPreview>> onStageSplit,
        Action<TransactionRowViewModel> onStageRevertSplit,
        Action<TransactionRowViewModel> onStageUnlinkTransfer)
    {
        _broker = broker ?? throw new ArgumentNullException(nameof(broker));
        AvailablePayees = availablePayees ?? throw new ArgumentNullException(nameof(availablePayees));
        AvailableTags = availableTags ?? throw new ArgumentNullException(nameof(availableTags));
        _hasPendingStagedOp = hasPendingStagedOp ?? throw new ArgumentNullException(nameof(hasPendingStagedOp));
        _onStageEdit = onStageEdit ?? throw new ArgumentNullException(nameof(onStageEdit));
        _onStageSplit = onStageSplit ?? throw new ArgumentNullException(nameof(onStageSplit));
        _onStageRevertSplit = onStageRevertSplit ?? throw new ArgumentNullException(nameof(onStageRevertSplit));
        _onStageUnlinkTransfer = onStageUnlinkTransfer ?? throw new ArgumentNullException(nameof(onStageUnlinkTransfer));
    }

    // =========================================================================
    // PUBLIC LIFECYCLE
    // =========================================================================

    public void OpenForTransaction(TransactionRowViewModel? transaction)
    {
        ClearSplitLines();
        SelectedTabIndex = 0;

        if (transaction == null)
        {
            IsPanelVisible = false;
            SelectedTransaction = null;
            RecalculateSplitSummary();
            return;
        }

        SelectedTransaction = transaction;

        // Capture baseline snapshot before setting form inputs
        _initialDate = transaction.Date;
        _initialDebitText = transaction.Debit.ToString("0.00");
        _initialCreditText = transaction.Credit.ToString("0.00");
        _initialPayee = transaction.PayeeName ?? string.Empty;
        _initialTag = transaction.TagName ?? string.Empty;
        _initialMemo = transaction.Memo ?? string.Empty;

        EditDate = new DateTimeOffset(transaction.Date);
        EditDebitText = _initialDebitText;
        EditCreditText = _initialCreditText;
        EditPayee = _initialPayee;
        EditTag = _initialTag;
        EditMemo = _initialMemo;
        RawAmountText = transaction.RawAmountText ?? string.Empty;
        IsPanelVisible = true;

        ValidateEditForm();
        RecalculateSplitSummary();
        NotifyStructuralStates();
    }

    public void NotifyStagedStateChanged()
    {
        OnPropertyChanged(nameof(SplitTabDisabledReason));
        OnPropertyChanged(nameof(CanSwitchToSplitTab));
    }

    // =========================================================================
    // CHANGE HOOKS
    // =========================================================================

    partial void OnSelectedTransactionChanged(TransactionRowViewModel? value) => NotifyStructuralStates();

    partial void OnSelectedTabIndexChanged(int value)
    {
        // Hard block: never allow entering Split tab if any lock condition holds
        if (value == 1 && !CanSwitchToSplitTab)
        {
            SelectedTabIndex = 0;
            return;
        }

        // Seed 2 starter lines automatically the first time the user switches into Split tab
        if (value == 1 && SplitTransactions.Count == 0 && SelectedTransaction != null)
        {
            AddSplitLine();
        }
    }

    partial void OnEditDateChanged(DateTimeOffset? value) => OnDetailsFieldEdited();
    partial void OnEditDebitTextChanged(string value) => OnDetailsFieldEdited();
    partial void OnEditCreditTextChanged(string value) => OnDetailsFieldEdited();
    partial void OnEditPayeeChanged(string value) => OnDetailsFieldEdited();
    partial void OnEditTagChanged(string value) => OnDetailsFieldEdited();
    partial void OnEditMemoChanged(string value) => OnDetailsFieldEdited();

    private void OnDetailsFieldEdited()
    {
        ValidateEditForm();
        OnPropertyChanged(nameof(HasUnsavedDetailsChanges));
        OnPropertyChanged(nameof(SplitTabDisabledReason));
        OnPropertyChanged(nameof(CanSwitchToSplitTab));
    }

    // =========================================================================
    // COMMANDS
    // =========================================================================

    [RelayCommand]
    private void CancelEdit()
    {
        ClearSplitLines();
        SelectedTabIndex = 0;
        IsPanelVisible = false;
        SelectedTransaction = null;
    }

    /// <summary>
    /// Single sticky primary footer button: routes strictly to the active tab's operation.
    /// </summary>
    [RelayCommand]
    private void StagePanelAction()
    {
        if (IsSplitMode)
            StageSplit();
        else
            StageDetailsUpdate();
    }

    [RelayCommand]
    private void AddSplitLine()
    {
        if (!CanAddSplitLine) return;

        var line = new SplitLineViewModel
        {
            LineNumber = SplitTransactions.Count + 1,
            SplitAmount = SplitRemainingAmount > 0 ? SplitRemainingAmount.ToString("0.00") : "0.00",
            SplitTag = string.Empty,
            SplitPayee = string.Empty
        };

        // Validate once BEFORE subscribing to PropertyChanged so validation never recurses.
        line.Validate();
        line.PropertyChanged += OnSplitLinePropertyChanged;
        SplitTransactions.Add(line);
        RecalculateSplitSummary();
    }

    [RelayCommand]
    private void RemoveSplitLine(SplitLineViewModel? splitLine)
    {
        if (splitLine == null) return;

        splitLine.PropertyChanged -= OnSplitLinePropertyChanged;
        SplitTransactions.Remove(splitLine);

        for (int i = 0; i < SplitTransactions.Count; i++)
        {
            SplitTransactions[i].LineNumber = i + 1;
        }

        RecalculateSplitSummary();
    }

    [RelayCommand]
    private void RevertSplit()
    {
        if (SelectedTransaction == null || !CanRevertSplit) return;

        var target = SelectedTransaction;
        ClearSplitLines();
        IsPanelVisible = false;
        SelectedTransaction = null;

        _onStageRevertSplit(target);
    }

    [RelayCommand]
    private void UnlinkTransfer()
    {
        if (SelectedTransaction == null || !CanUnlinkTransfer) return;

        var target = SelectedTransaction;
        ClearSplitLines();
        IsPanelVisible = false;
        SelectedTransaction = null;

        _onStageUnlinkTransfer(target);
    }

    // =========================================================================
    // STAGING LOGIC (100% IN-MEMORY — ZERO DATABASE WRITES BEFORE COMMIT)
    // =========================================================================

    private void StageDetailsUpdate()
    {
        if (SelectedTransaction == null) return;
        if (!ValidateEditForm())
        {
            _broker.Send(new ToastNotificationMessage("Fix the highlighted validation errors before staging.", NotificationType.Warning));
            return;
        }

        decimal parsedDebit = CanEditAmounts
            ? InputValidator.ValidateDecimal(EditDebitText, "Debit", isRequired: false, min: 0m, maxDecimalPlaces: 2, allowZero: true).Value
            : SelectedTransaction.Debit;
        decimal parsedCredit = CanEditAmounts
            ? InputValidator.ValidateDecimal(EditCreditText, "Credit", isRequired: false, min: 0m, maxDecimalPlaces: 2, allowZero: true).Value
            : SelectedTransaction.Credit;
        DateTime finalDate = CanEditDate ? EditDate!.Value.DateTime : SelectedTransaction.Date;

        string sanitizedPayee = InputValidator.ValidateTaxonomyName(EditPayee, "Payee", isRequired: false).Value;
        string sanitizedTag = InputValidator.ValidateTaxonomyName(EditTag, "Tag", isRequired: false).Value;
        string? finalTag = CanEditTag
            ? (string.IsNullOrEmpty(sanitizedTag) ? null : sanitizedTag)
            : SelectedTransaction.TagName;
        string sanitizedMemo = InputValidator.ValidateText(EditMemo, "Memo", isRequired: false, maxLength: 300, allowNewlines: true).Value;

        decimal originalDebit = SelectedTransaction.Debit;
        decimal originalCredit = SelectedTransaction.Credit;

        SelectedTransaction.Date = finalDate;
        SelectedTransaction.Debit = parsedDebit;
        SelectedTransaction.Credit = parsedCredit;
        SelectedTransaction.PayeeName = string.IsNullOrEmpty(sanitizedPayee) ? null : sanitizedPayee;
        SelectedTransaction.TagName = finalTag;
        SelectedTransaction.Memo = string.IsNullOrEmpty(sanitizedMemo) ? null : sanitizedMemo;

        // Deterministically recalculate ReviewStatus (matching backend TransactionService):
        // Keeps structural flags (IsSplitParent, InvalidDescription) and ensures unresolved
        // non-critical flags (like MissingTag) remain active after critical errors are fixed.
        var updatedFlags = SelectedTransaction.ReviewStatus & (ReviewFlags.IsSplitParent | ReviewFlags.InvalidDescription);

        bool hasValidSingleAmount =
            (parsedDebit > 0m && parsedCredit == 0m) ||
            (parsedCredit > 0m && parsedDebit == 0m);

        if (!hasValidSingleAmount) updatedFlags |= ReviewFlags.InvalidAmount;
        if (!EditDate.HasValue) updatedFlags |= ReviewFlags.InvalidDate;
        // Payee is only required on Credit transactions; Debit rows without a Payee stay clean.
        if (parsedCredit > 0m && string.IsNullOrWhiteSpace(SelectedTransaction.PayeeName))
            updatedFlags |= ReviewFlags.MissingPayee;
        if (string.IsNullOrWhiteSpace(SelectedTransaction.TagName)) updatedFlags |= ReviewFlags.MissingTag;

        SelectedTransaction.ReviewStatus = updatedFlags;

        var row = SelectedTransaction;
        IsPanelVisible = false;
        SelectedTransaction = null;

        _onStageEdit(row, originalDebit, originalCredit);
    }

    private void StageSplit()
    {
        if (SelectedTransaction == null || !SplitTransactions.Any()) return;

        if (!CanSwitchToSplitTab)
        {
            _broker.Send(new ToastNotificationMessage(SplitTabDisabledReason ?? "Cannot split this transaction.", NotificationType.Warning));
            return;
        }

        if (SplitTransactions.Any(s => !s.Validate()))
        {
            _broker.Send(new ToastNotificationMessage("Fix validation errors in split lines before staging.", NotificationType.Warning));
            return;
        }

        decimal targetTotal = SelectedTransaction.Debit > 0 ? SelectedTransaction.Debit : SelectedTransaction.Credit;
        decimal currentSplitTotal = 0m;
        var splitPreviews = new List<StagedSplitChildPreview>();

        // Pure in-memory staging: new Tags/Payees are NOT written to SQLite here.
        // StagingReviewModalViewModel resolves/creates them only when the user clicks Commit.
        foreach (var split in SplitTransactions)
        {
            if (decimal.TryParse(split.SplitAmount, out decimal amount) && amount > 0)
            {
                currentSplitTotal += amount;
                var trimmedTag = string.IsNullOrWhiteSpace(split.SplitTag) ? null : split.SplitTag.Trim();
                var trimmedPayee = string.IsNullOrWhiteSpace(split.SplitPayee) ? null : split.SplitPayee.Trim();

                splitPreviews.Add(new StagedSplitChildPreview
                {
                    LineNumber = splitPreviews.Count + 1,
                    RawPayeeName = trimmedPayee,
                    RawTagName = trimmedTag,
                    PayeeDisplay = trimmedPayee ?? "—",
                    TagDisplay = trimmedTag ?? "—",
                    Debit = SelectedTransaction.Debit > 0 ? amount : 0m,
                    Credit = SelectedTransaction.Credit > 0 ? amount : 0m
                });
            }
        }

        if (splitPreviews.Count < 2)
        {
            _broker.Send(new ToastNotificationMessage("Add at least two split lines with valid amounts.", NotificationType.Warning));
            return;
        }

        // FRACTIONAL MATH GUARDRAIL: Auto-correct minor rounding remainders (<= 0.05) on the final line.
        decimal difference = targetTotal - currentSplitTotal;
        if (difference != 0m && Math.Abs(difference) <= 0.05m)
        {
            var lastPreview = splitPreviews[^1];
            if (SelectedTransaction.Debit > 0)
                lastPreview.Debit += difference;
            else
                lastPreview.Credit += difference;

            _broker.Send(new ToastNotificationMessage(
                $"Fractional difference of {difference:N2} auto-corrected on the last line.",
                NotificationType.Info));
        }
        else if (difference != 0m)
        {
            _broker.Send(new ToastNotificationMessage(
                $"Split total must equal {targetTotal:N2} (Remaining: {difference:N2}).",
                NotificationType.Warning));
            return;
        }

        var parentRow = SelectedTransaction;
        ClearSplitLines();
        SelectedTabIndex = 0;
        IsPanelVisible = false;
        SelectedTransaction = null;

        _onStageSplit(parentRow, splitPreviews);
    }

    // =========================================================================
    // VALIDATION & SPLIT SUMMARY HELPERS
    // =========================================================================

    private bool ValidateEditForm()
    {
        if (SelectedTransaction == null)
        {
            CanStageUpdates = false;
            return false;
        }

        // Skip validation on fields that are structurally locked (Split Parents/Children & Linked Transfers)
        // so disabled 0.00 inputs never raise false "must be greater than 0" errors.
        bool dateValid = true;
        if (CanEditDate)
        {
            var dateRes = InputValidator.ValidateDate(EditDate, "Date", isRequired: true, maxDate: DateTimeOffset.Now.AddDays(1));
            EditDateError = dateRes.ErrorMessage;
            dateValid = dateRes.IsValid;
        }
        else
        {
            EditDateError = null;
        }

        bool amountsValid = true;
        if (CanEditAmounts)
        {
            var debitRes = InputValidator.ValidateDecimal(EditDebitText, "Debit", isRequired: false, min: 0m, maxDecimalPlaces: 2, allowZero: true);
            var creditRes = InputValidator.ValidateDecimal(EditCreditText, "Credit", isRequired: false, min: 0m, maxDecimalPlaces: 2, allowZero: true);

            EditDebitError = debitRes.ErrorMessage;
            EditCreditError = creditRes.ErrorMessage;

            if (debitRes.IsValid && creditRes.IsValid)
            {
                var pairRes = InputValidator.ValidateDebitCreditPair(debitRes.Value, creditRes.Value, requireNonZero: true);
                EditAmountPairError = pairRes.IsValid ? null : pairRes.ErrorMessage;
            }
            else
            {
                EditAmountPairError = null;
            }

            amountsValid = debitRes.IsValid && creditRes.IsValid && !HasEditAmountPairError;
        }
        else
        {
            EditDebitError = null;
            EditCreditError = null;
            EditAmountPairError = null;
        }

        var payeeRes = InputValidator.ValidateTaxonomyName(EditPayee, "Payee", isRequired: false);
        EditPayeeError = payeeRes.ErrorMessage;

        bool tagValid = true;
        if (CanEditTag)
        {
            var tagRes = InputValidator.ValidateTaxonomyName(EditTag, "Tag", isRequired: false);
            EditTagError = tagRes.ErrorMessage;
            tagValid = tagRes.IsValid;
        }
        else
        {
            EditTagError = null;
        }

        var memoRes = InputValidator.ValidateText(EditMemo, "Memo", isRequired: false, maxLength: 300, allowNewlines: true);
        EditMemoError = memoRes.ErrorMessage;

        CanStageUpdates = HasUnsavedDetailsChanges &&
                          dateValid &&
                          amountsValid &&
                          payeeRes.IsValid &&
                          tagValid &&
                          memoRes.IsValid;

        return CanStageUpdates;
    }

    private void OnSplitLinePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SplitLineViewModel.SplitAmount)
            or nameof(SplitLineViewModel.SplitTag)
            or nameof(SplitLineViewModel.SplitPayee))
        {
            RecalculateSplitSummary();
        }
    }

    private void ClearSplitLines()
    {
        foreach (var line in SplitTransactions)
            line.PropertyChanged -= OnSplitLinePropertyChanged;

        SplitTransactions.Clear();
    }

    private void RecalculateSplitSummary()
    {
        SplitTargetAmount = SelectedTransaction == null
            ? 0m
            : (SelectedTransaction.Debit > 0 ? SelectedTransaction.Debit : SelectedTransaction.Credit);

        decimal allocated = 0m;
        int validLines = 0;
        bool allLinesValid = true;

        foreach (var line in SplitTransactions)
        {
            if (line.IsValid)
            {
                allocated += line.ParsedAmount;
                validLines++;
            }
            else
            {
                allLinesValid = false;
            }
        }

        SplitAllocatedAmount = allocated;
        SplitRemainingAmount = SplitTargetAmount - allocated;
        CanCommitSplit = allLinesValid && validLines >= 2 && Math.Abs(SplitRemainingAmount) <= 0.05m;

        SplitStatusColor = CanCommitSplit
            ? ThemeBrushHelper.Resolve("AccentSuccess", Brushes.SeaGreen)
            : (SplitRemainingAmount < -0.05m
                ? ThemeBrushHelper.Resolve("TextDanger", Brushes.IndianRed)
                : ThemeBrushHelper.Resolve("AccentWarning", Brushes.Orange));

        OnPropertyChanged(nameof(CanAddSplitLine));
    }

    private void NotifyStructuralStates()
    {
        OnPropertyChanged(nameof(CanEditDate));
        OnPropertyChanged(nameof(CanEditAmounts));
        OnPropertyChanged(nameof(CanEditTag));
        OnPropertyChanged(nameof(ShowSplitAmountLockNotice));
        OnPropertyChanged(nameof(ShowTransferLockNotice));
        OnPropertyChanged(nameof(CanRevertSplit));
        OnPropertyChanged(nameof(CanUnlinkTransfer));
        OnPropertyChanged(nameof(HasUnsavedDetailsChanges));
        OnPropertyChanged(nameof(SplitTabDisabledReason));
        OnPropertyChanged(nameof(CanSwitchToSplitTab));
        OnPropertyChanged(nameof(IsSplitMode));
        OnPropertyChanged(nameof(CanExecutePrimaryPanelAction));
    }

    public void Dispose()
    {
        ClearSplitLines();
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Represents a single split allocation line inside the Slide-In Edit Panel's Split tab.
/// </summary>
public partial class SplitLineViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LineHeader))]
    private int _lineNumber = 1;

    [ObservableProperty] private string _splitAmount = string.Empty;
    [ObservableProperty] private string _splitTag = string.Empty;
    [ObservableProperty] private string _splitPayee = string.Empty;

    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasAmountError))] private string? _amountError;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasTagError))] private string? _tagError;
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasPayeeError))] private string? _payeeError;

    public string LineHeader => $"Split #{LineNumber}";
    public bool HasAmountError => !string.IsNullOrEmpty(AmountError);
    public bool HasTagError => !string.IsNullOrEmpty(TagError);
    public bool HasPayeeError => !string.IsNullOrEmpty(PayeeError);
    public bool IsValid => !HasAmountError && !HasTagError && !HasPayeeError;

    public decimal ParsedAmount { get; private set; }

    partial void OnSplitAmountChanged(string value) => Validate();
    partial void OnSplitTagChanged(string value) => Validate();
    partial void OnSplitPayeeChanged(string value) => Validate();

    public bool Validate()
    {
        bool wasValid = IsValid;

        var amountRes = InputValidator.ValidateDecimal(SplitAmount, "Split Amount", isRequired: true, min: 0m, maxDecimalPlaces: 2, allowZero: false);
        var tagRes = InputValidator.ValidateTaxonomyName(SplitTag, "Tag", isRequired: false);
        var payeeRes = InputValidator.ValidateTaxonomyName(SplitPayee, "Payee", isRequired: false);

        ParsedAmount = amountRes.IsValid ? amountRes.Value : 0m;
        AmountError = amountRes.ErrorMessage;
        TagError = tagRes.ErrorMessage;
        PayeeError = payeeRes.ErrorMessage;

        // Only raise IsValid notification when the boolean actually flips (prevents re-entrant loops).
        if (wasValid != IsValid)
        {
            OnPropertyChanged(nameof(IsValid));
        }

        return IsValid;
    }
}