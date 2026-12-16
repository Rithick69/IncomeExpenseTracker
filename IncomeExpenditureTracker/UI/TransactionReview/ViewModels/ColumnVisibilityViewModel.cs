using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;

namespace IncomeExpenditureTracker.UI.TransactionReview;

/// <summary>
/// Manages customizable column visibility and persistence for the Ledger DataGrid.
/// </summary>
public partial class ColumnVisibilityViewModel : ObservableObject, IDisposable
{
    private bool _isUpdating;

    public ObservableCollection<ColumnToggleOption> Options { get; } = new();

    [ObservableProperty] private bool _isAllSelected = true;
    [ObservableProperty] private string _buttonText = "Columns";

    // Strongly-typed visibility flags for compiled DataGridColumn bindings
    [ObservableProperty] private bool _showDate = true;
    [ObservableProperty] private bool _showAccount = true;
    [ObservableProperty] private bool _showMerchant = true;
    [ObservableProperty] private bool _showPayee = true;
    [ObservableProperty] private bool _showTag = true;
    [ObservableProperty] private bool _showDebit = true;
    [ObservableProperty] private bool _showCredit = true;
    [ObservableProperty] private bool _showStatus = true;
    [ObservableProperty] private bool _showMemo = true;

    public ColumnVisibilityViewModel()
    {
        AddOption("Date", "Date", v => ShowDate = v);
        AddOption("Account", "Account", v => ShowAccount = v);
        AddOption("Merchant", "Merchant", v => ShowMerchant = v);
        AddOption("Payee", "Payee", v => ShowPayee = v);
        AddOption("Tag", "Tag", v => ShowTag = v);
        AddOption("Debit", "Debit", v => ShowDebit = v);
        AddOption("Credit", "Credit", v => ShowCredit = v);
        AddOption("Status", "Status", v => ShowStatus = v);
        AddOption("Memo", "Memo", v => ShowMemo = v);

        RestoreSavedState();
    }

    public void ResetToDefaults()
    {
        _isUpdating = true;
        try
        {
            foreach (var option in Options)
            {
                option.IsVisible = true;
                option.Apply(true);
            }

            IsAllSelected = true;
            UpdateButtonText();
        }
        finally
        {
            _isUpdating = false;
        }
    }

    private void AddOption(string key, string displayName, Action<bool> apply)
    {
        var option = new ColumnToggleOption(key, displayName, apply);
        option.PropertyChanged += OnOptionPropertyChanged;
        Options.Add(option);
    }

    private void RestoreSavedState()
    {
        var saved = LedgerColumnPreferencesStore.Load().Visibility;

        _isUpdating = true;
        try
        {
            foreach (var option in Options)
            {
                bool visible = !saved.TryGetValue(option.Key, out var storedValue) || storedValue;
                option.IsVisible = visible;
                option.Apply(visible);
            }

            IsAllSelected = Options.All(o => o.IsVisible);
            UpdateButtonText();
        }
        finally
        {
            _isUpdating = false;
        }
    }

    partial void OnIsAllSelectedChanged(bool value)
    {
        if (_isUpdating) return;

        _isUpdating = true;
        try
        {
            foreach (var option in Options)
            {
                option.IsVisible = value;
                option.Apply(value);
            }

            UpdateButtonText();
            LedgerColumnPreferencesStore.SaveVisibility(Options);
        }
        finally
        {
            _isUpdating = false;
        }
    }

    private void OnOptionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_isUpdating || e.PropertyName != nameof(ColumnToggleOption.IsVisible) || sender is not ColumnToggleOption opt)
            return;

        _isUpdating = true;
        try
        {
            opt.Apply(opt.IsVisible);
            IsAllSelected = Options.All(o => o.IsVisible);
            UpdateButtonText();
            LedgerColumnPreferencesStore.SaveVisibility(Options);
        }
        finally
        {
            _isUpdating = false;
        }
    }

    private void UpdateButtonText()
    {
        int visibleCount = Options.Count(o => o.IsVisible);
        ButtonText = visibleCount == Options.Count
            ? "Columns"
            : $"Columns ({visibleCount}/{Options.Count})";
    }

    public void Dispose()
    {
        foreach (var option in Options)
            option.PropertyChanged -= OnOptionPropertyChanged;

        GC.SuppressFinalize(this);
    }
}

public partial class ColumnToggleOption : ObservableObject
{
    public string Key { get; }
    public string DisplayName { get; }
    public Action<bool> Apply { get; }

    [ObservableProperty]
    private bool _isVisible = true;

    public ColumnToggleOption(string key, string displayName, Action<bool> apply)
    {
        Key = key;
        DisplayName = displayName;
        Apply = apply;
    }
}