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

    public ObservableCollection<TransactionRowViewModel> SplitChildren { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpandToggleIcon))]
    private bool _isSplitExpanded;

    public bool HasSplitChildren => IsSplitParent && SplitChildren.Count > 0;
    public string SplitBadgeText => $"{SplitChildren.Count} splits";
    public string ExpandToggleIcon => IsSplitExpanded ? "▾" : "▸";

    /// <summary>True on the final child row of a split family so the UI closes the L-border beneath it.</summary>
    [ObservableProperty] private bool _isLastSplitChild;

    [RelayCommand]
    private void ToggleSplitExpanded()
    {
        if (HasSplitChildren)
            IsSplitExpanded = !IsSplitExpanded;
    }

    public void NotifySplitChildrenChanged()
    {
        OnPropertyChanged(nameof(HasSplitChildren));
        OnPropertyChanged(nameof(SplitBadgeText));
    }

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
            var notes = new List<string>();
            if (ReviewStatus.HasFlag(ReviewFlags.InvalidAmount)) notes.Add("• Critical: Invalid Amount");
            if (ReviewStatus.HasFlag(ReviewFlags.InvalidDate)) notes.Add("• Critical: Invalid Date");
            if (ReviewStatus.HasFlag(ReviewFlags.InvalidDescription)) notes.Add("• Critical: Invalid Description");
            if (ReviewStatus.HasFlag(ReviewFlags.MissingPayee)) notes.Add("• Missing Payee");
            if (ReviewStatus.HasFlag(ReviewFlags.MissingTag)) notes.Add("• Missing Tag");
            if (IsSplitParent) notes.Add($"• Split Parent ({SplitChildren.Count} lines)");
            if (IsTransfer) notes.Add($"• Linked Transfer (↔ Tx #{LinkedTransactionId})");

            return notes.Count == 0 ? "Clean — no issues" : string.Join(Environment.NewLine, notes);
        }
    }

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
            LinkedTransactionId = txn.LinkedTransactionId
        };
    }
}