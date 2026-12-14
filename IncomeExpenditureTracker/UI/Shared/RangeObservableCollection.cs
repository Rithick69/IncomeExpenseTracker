using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace IncomeExpenditureTracker.UI.Shared;

/// <summary>
/// ObservableCollection with batch mutation support (ReplaceAll, InsertRange, RemoveRange)
/// that suppresses per-item CollectionChanged churn and emits a single Reset notification.
/// </summary>
public class RangeObservableCollection<T> : ObservableCollection<T>
{
    private bool _suppressNotification;

    protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        if (!_suppressNotification)
            base.OnCollectionChanged(e);
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (!_suppressNotification)
            base.OnPropertyChanged(e);
    }

    public void ReplaceAll(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        _suppressNotification = true;
        try
        {
            Items.Clear();
            foreach (var item in items)
                Items.Add(item);
        }
        finally
        {
            _suppressNotification = false;
            RaiseReset();
        }
    }

    public void InsertRange(int index, IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (index < 0 || index > Items.Count)
            throw new ArgumentOutOfRangeException(nameof(index));

        _suppressNotification = true;
        try
        {
            int insertAt = index;
            foreach (var item in items)
                Items.Insert(insertAt++, item);
        }
        finally
        {
            _suppressNotification = false;
            RaiseReset();
        }
    }

    public void RemoveRange(IEnumerable<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        _suppressNotification = true;
        bool removedAny = false;
        try
        {
            foreach (var item in items)
            {
                if (Items.Remove(item))
                    removedAny = true;
            }
        }
        finally
        {
            _suppressNotification = false;
            if (removedAny)
                RaiseReset();
        }
    }

    private void RaiseReset()
    {
        base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        base.OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        base.OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}