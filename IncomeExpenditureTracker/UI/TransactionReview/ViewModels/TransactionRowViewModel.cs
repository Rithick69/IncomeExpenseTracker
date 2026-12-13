using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IncomeExpenditureTracker.Models;

namespace IncomeExpenditureTracker.UI.TransactionReview;

/// <summary>
/// Safely looks up theme brushes (Light/Dark) from App.axaml resources.
/// Falls back cleanly to built-in brushes during headless xUnit tests where Application.Current is null.
/// </summary>
internal static class ThemeBrushHelper
{
    public static IBrush Resolve(string resourceKey, IBrush fallback)
    {
        var app = Application.Current;
        if (app != null &&
            app.TryGetResource(resourceKey, app.ActualThemeVariant, out var resource) &&
            resource is IBrush brush)
        {
            return brush;
        }

        return fallback;
    }
}

/// <summary>
/// Represents a single row in the Ledger DataGrid with priority-based status icon helpers
/// and expandable split-child state.
/// </summary>
public partial class TransactionRowViewModel : ObservableObject
{
    // Critical faults: block splitting and transfer linking until fixed.
    private const ReviewFlags HighPriorityFlags =
        ReviewFlags.InvalidAmount | ReviewFlags.InvalidDate | ReviewFlags.InvalidDescription;

    // Non-critical taxonomy warnings: stay visible after critical faults are resolved.
    private const ReviewFlags MediumPriorityFlags =
        ReviewFlags.MissingPayee | ReviewFlags.MissingTag;

    [ObservableProperty] private int _id;
    [ObservableProperty] private int _accountId;
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isStaged;
    [ObservableProperty] private DateTime _date;
    [ObservableProperty] private string _accountName = string.Empty;
    [ObservableProperty] private string _sanitizedSource = string.Empty;
    [ObservableProperty] private string _rawDescription = string.Empty;
    [ObservableProperty] private string? _payeeName;
    [ObservableProperty] private string? _tagName;
    [ObservableProperty] private decimal _debit;
    [ObservableProperty] private decimal _credit;
    [ObservableProperty] private string? _rawAmountText;
    [ObservableProperty] private decimal _runningBalance;
    [ObservableProperty] private string? _memo;

    // =========================================================================
    // SHARED EXPANDABLE TREE STATE (Splits, Linked Transfers & Future Groups)
    // =========================================================================

    /// <summary>
    /// True for purely visual grouping rows (e.g., Linked Transfer header) that do NOT exist in SQLite.
    /// Hides Select/Edit/Debit/Credit cells so it acts cleanly as an expandable label.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelectRow))]
    [NotifyPropertyChangedFor(nameof(HasChildren))]
    [NotifyPropertyChangedFor(nameof(GroupBadgeText))]
    private bool _isVirtualGroupHeader;

    /// <summary>True for any expanded child row nested under a Split Parent or Transfer Group Header.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSelectRow))]
    private bool _isChildRow;

    /// <summary>True on the final child row of a group so the UI closes the Indigo L-border beneath it.</summary>
    [ObservableProperty]
    private bool _isLastChildRow;

    /// <summary>Child rows expanded directly underneath this row in the DataGrid.</summary>
    public ObservableCollection<TransactionRowViewModel> ChildRows { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpandToggleIcon))]
    private bool _isExpanded;

    public bool HasChildren => ChildRows.Count > 0;
    public bool CanSelectRow => !IsChildRow && !IsVirtualGroupHeader;
    public string ExpandToggleIcon => IsExpanded ? "▾" : "▸";

    /// <summary>Tooltip text for the dedicated Expander button.</summary>
    public string GroupBadgeText => IsVirtualGroupHeader
        ? $"Linked Transfer ({ChildRows.Count} legs)"
        : $"{ChildRows.Count} splits";

    [RelayCommand]
    private void ToggleExpanded()
    {
        if (HasChildren)
            IsExpanded = !IsExpanded;
    }

    public void NotifyChildrenChanged()
    {
        OnPropertyChanged(nameof(HasChildren));
        OnPropertyChanged(nameof(GroupBadgeText));
    }

    // =========================================================================
    // ACCOUNTING / STRUCTURAL FLAGS
    // =========================================================================

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSplitChild))]
    private int? _parentTransactionId;

    public bool IsSplitChild => ParentTransactionId.HasValue;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTransfer))]
    [NotifyPropertyChangedFor(nameof(StatusIcon))]
    [NotifyPropertyChangedFor(nameof(StatusColor))]
    [NotifyPropertyChangedFor(nameof(StatusTooltip))]
    private int? _linkedTransactionId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSplitParent))]
    [NotifyPropertyChangedFor(nameof(HasCriticalError))]
    [NotifyPropertyChangedFor(nameof(HasTaxonomyError))]
    [NotifyPropertyChangedFor(nameof(StatusDisplay))]
    [NotifyPropertyChangedFor(nameof(StatusIcon))]
    [NotifyPropertyChangedFor(nameof(StatusColor))]
    [NotifyPropertyChangedFor(nameof(StatusTooltip))]
    private ReviewFlags _reviewStatus;

    public bool IsSplitParent => ReviewStatus.HasFlag(ReviewFlags.IsSplitParent);
    public bool IsTransfer => LinkedTransactionId.HasValue;
    public bool HasCriticalError => (ReviewStatus & HighPriorityFlags) != 0;
    public bool HasTaxonomyError => (ReviewStatus & MediumPriorityFlags) != 0;
    public string StatusDisplay => ReviewStatus == ReviewFlags.None ? "Clean" : ReviewStatus.ToString();

    /// <summary>
    /// Displays the highest-priority icon for the row.
    /// When a critical error (⚠) is fixed, the icon automatically steps down to ⚑ if a Tag/Payee is still missing.
    /// </summary>
    public string StatusIcon
    {
        get
        {
            if (IsVirtualGroupHeader) return "⇄";
            if (HasCriticalError) return "⚠";
            if (HasTaxonomyError) return "⚑";
            if (IsTransfer) return "⇄";
            if (IsSplitParent) return "⑂";
            return "✓";
        }
    }

    /// <summary>
    /// Theme-aware IBrush matching the active Light/Dark dictionary (no raw hex strings).
    /// </summary>
    public IBrush StatusColor
    {
        get
        {
            if (IsVirtualGroupHeader) return ThemeBrushHelper.Resolve("AccentIndigo", Brushes.MediumSlateBlue);
            if (HasCriticalError) return ThemeBrushHelper.Resolve("TextDanger", Brushes.IndianRed);
            if (HasTaxonomyError) return ThemeBrushHelper.Resolve("AccentWarning", Brushes.Orange);
            if (IsTransfer || IsSplitParent) return ThemeBrushHelper.Resolve("AccentIndigo", Brushes.MediumSlateBlue);
            return ThemeBrushHelper.Resolve("AccentSuccess", Brushes.SeaGreen);
        }
    }

    /// <summary>
    /// Lists every active error or structural flag on separate lines so stacked errors are never hidden.
    /// </summary>
    public string StatusTooltip
    {
        get
        {
            if (IsVirtualGroupHeader)
                return RawDescription;

            var notes = new List<string>();
            if (ReviewStatus.HasFlag(ReviewFlags.InvalidAmount)) notes.Add("• Critical: Invalid Amount");
            if (ReviewStatus.HasFlag(ReviewFlags.InvalidDate)) notes.Add("• Critical: Invalid Date");
            if (ReviewStatus.HasFlag(ReviewFlags.InvalidDescription)) notes.Add("• Critical: Invalid Description");
            if (ReviewStatus.HasFlag(ReviewFlags.MissingPayee)) notes.Add("• Missing Payee");
            if (ReviewStatus.HasFlag(ReviewFlags.MissingTag)) notes.Add("• Missing Tag");
            if (IsSplitParent) notes.Add($"• Split Parent ({ChildRows.Count} lines)");
            if (IsTransfer) notes.Add($"• Linked Transfer (↔ Tx #{LinkedTransactionId})");

            return notes.Count == 0 ? "Clean — no issues" : string.Join(Environment.NewLine, notes);
        }
    }

    // =========================================================================
    // FACTORIES
    // =========================================================================

    public static TransactionRowViewModel FromEntity(Transaction txn, string accountName, string? payeeName, string? tagName)
    {
        return new TransactionRowViewModel
        {
            Id = txn.Id,
            AccountId = txn.AccountId,
            Date = txn.Date,
            AccountName = accountName,
            SanitizedSource = txn.Source,
            RawDescription = txn.Description,
            PayeeName = payeeName,
            TagName = tagName,
            Debit = txn.Debit,
            Credit = txn.Credit,
            ReviewStatus = txn.ReviewStatus,
            RawAmountText = txn.RawAmountText,
            RunningBalance = txn.RunningBalance,
            Memo = txn.Memo,
            ParentTransactionId = txn.ParentTransactionId,
            LinkedTransactionId = txn.LinkedTransactionId,
            IsChildRow = txn.ParentTransactionId.HasValue
        };
    }

    /// <summary>
    /// Creates a purely visual grouping header for a Linked Transfer pair (Debit leg + Credit leg).
    /// Leaves Account, Payee, Debit, Credit, and Memo empty so it reads clearly as a group label
    /// without injecting a fake 3rd transaction into SQLite or balances.
    /// </summary>
    public static TransactionRowViewModel CreateTransferGroupHeader(
        TransactionRowViewModel debitLeg,
        TransactionRowViewModel creditLeg)
    {
        debitLeg.IsChildRow = true;
        debitLeg.IsLastChildRow = false;

        creditLeg.IsChildRow = true;
        creditLeg.IsLastChildRow = true;

        var header = new TransactionRowViewModel
        {
            // Negative synthetic ID guarantees it can never collide with real SQLite row IDs.
            Id = -debitLeg.Id,
            IsVirtualGroupHeader = true,
            Date = debitLeg.Date,
            AccountName = string.Empty,
            SanitizedSource = $"{debitLeg.AccountName} → {creditLeg.AccountName}",
            RawDescription = $"Linked Transfer: {debitLeg.Debit:N2} (Tx #{debitLeg.Id} ↔ Tx #{creditLeg.Id})",
            PayeeName = null,
            TagName = debitLeg.TagName ?? "Transfer",
            Debit = 0m,
            Credit = 0m,
            Memo = string.Empty,
            LinkedTransactionId = creditLeg.Id,
            IsStaged = debitLeg.IsStaged || creditLeg.IsStaged
        };

        header.ChildRows.Add(debitLeg);
        header.ChildRows.Add(creditLeg);
        header.NotifyChildrenChanged();

        return header;
    }
}