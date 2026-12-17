using System;
using System.Threading;
using System.Threading.Tasks;

namespace IncomeExpenditureTracker.UI.Shared;

/// <summary>
/// Coalesces rapid bursts of events (such as typing in a SearchBox or AutoCompleteBox)
/// into a single execution after the user pauses for <paramref name="delayMs"/> milliseconds.
///
/// Key safety guarantees:
/// 1. Race-free cancellation: A newer keystroke cancels the previous timer before it runs.
/// 2. Safe disposal: Each scheduled run owns and disposes its own CancellationTokenSource
///    in 'finally', preventing ObjectDisposedException when keystrokes overlap.
/// 3. Clean teardown: Disposing the dispatcher cancels any pending work so nothing runs
///    after a View or Modal is closed.
/// </summary>
public sealed class DebounceDispatcher : IDisposable
{
    private readonly int _delayMs;
    private CancellationTokenSource? _activeCts;
    private bool _isDisposed;

    public DebounceDispatcher(int delayMs = 250)
    {
        _delayMs = Math.Max(0, delayMs);
    }

    /// <summary>
    /// Schedules a synchronous action (e.g., an in-memory filter) to run after the debounce delay.
    /// Cancels any previously scheduled run that hasn't executed yet.
    /// </summary>
    public void Debounce(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        DebounceAsync(_ =>
        {
            action();
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// Schedules an async operation (e.g., a SQLite paginated search or AutoComplete lookup)
    /// to run after the debounce delay. Passes a CancellationToken that is automatically
    /// cancelled if the user types again or the ViewModel is disposed.
    /// </summary>
    public void DebounceAsync(Func<CancellationToken, Task> asyncAction, Action<Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(asyncAction);
        if (_isDisposed) return;

        // Create a fresh token for THIS specific keystroke and atomically swap it in.
        // Cancel the previous keystroke's token so its Task.Delay wakes up and exits early.
        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _activeCts, cts);
        try { previous?.Cancel(); } catch (ObjectDisposedException) { }

        _ = RunDebouncedAsync(cts, asyncAction, onError);
    }

    /// <summary>Cancels any pending debounced run immediately (e.g., when clicking "Clear").</summary>
    public void CancelPending()
    {
        var previous = Interlocked.Exchange(ref _activeCts, null);
        try { previous?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task RunDebouncedAsync(
        CancellationTokenSource cts,
        Func<CancellationToken, Task> asyncAction,
        Action<Exception>? onError)
    {
        try
        {
            // Wait for the user to pause typing. Throws TaskCanceledException if another keystroke arrives.
            if (_delayMs > 0)
                await Task.Delay(_delayMs, cts.Token);

            // Guard against the ViewModel being disposed right as the timer finishes.
            if (_isDisposed || cts.IsCancellationRequested)
                return;

            await asyncAction(cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Normal behavior whenever a newer keystroke supersedes this one.
        }
        catch (Exception ex)
        {
            // Never let an unobserved exception crash the desktop app; forward to logger if provided.
            onError?.Invoke(ex);
        }
        finally
        {
            // Clear _activeCts only if we are still the latest run, then safely dispose our own CTS.
            Interlocked.CompareExchange(ref _activeCts, null, cts);
            cts.Dispose();
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        CancelPending();
    }
}