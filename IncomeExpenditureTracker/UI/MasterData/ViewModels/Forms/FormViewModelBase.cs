using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Messaging;
using IncomeExpenditureTracker.Services.Orchestration;
using IncomeExpenditureTracker.UI.Shared;

/// <summary>
/// _propertyDebounceCts (Per-field timer): Previously, one shared timer (_debounceCts) cancelled Field A's uniqueness check if you quickly tabbed into Field B. Giving each field its own dictionary entry stops fields from cancelling each other.
/// _propertyValidationVersions (Latest-request counter): Each keystroke increments a number (1 → 2 → 3). If check #1 finishes after check #2, its version no longer matches the latest number, so its stale result is thrown away.
/// IsValidating & IsSaving (Button locks): Disables the Save button while a uniqueness check is still running (preventing saving before the DB answers) and while a save is already in flight (preventing double-click duplicate inserts).
/// ViewToken (Safe modal close): Captures ViewCts.Token once in the constructor so background checks still see the cancellation signal if the user closes the modal mid-flight, without crashing with ObjectDisposedException.
/// </summary>
namespace IncomeExpenditureTracker.UI.MasterData
{
    public abstract partial class FormViewModelBase : ViewModelBase, INotifyDataErrorInfo
    {
        protected readonly IMasterDataOrchestrator Orchestrator;
        protected readonly IApplicationBroker _broker;
        private readonly CancellationTokenSource _viewCts = new();
        protected CancellationToken ViewToken { get; }

        private readonly ConcurrentDictionary<string, CancellationTokenSource> _propertyDebounceCts = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, long> _propertyValidationVersions = new(StringComparer.Ordinal);
        private int _activeValidationCount;
        private bool _isDisposed;

        public bool IsUpdateMode { get; }
        protected int? ExcludeId { get; }

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
        [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
        private bool _isSaving;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
        private bool _isValidating;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
        private bool _isInitializing;

        protected FormViewModelBase(IMasterDataOrchestrator orchestrator, IApplicationBroker broker, int? entityId)
            : base(broker)
        {
            Orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
            _broker = broker ?? throw new ArgumentNullException(nameof(broker));
            ExcludeId = entityId;
            IsUpdateMode = entityId.HasValue;
            ViewToken = _viewCts.Token;
        }

        // --- ABSTRACT METHODS FOR CHILD CLASSES ---
        protected abstract Task ExecuteSaveAsync(CancellationToken ct);
        protected abstract bool CanSave();

        // --- VALIDATION ENGINE (INotifyDataErrorInfo) ---
        private readonly Dictionary<string, List<string>> _errors = new(StringComparer.Ordinal);
        public bool HasErrors => _errors.Count > 0;
        public event EventHandler<DataErrorsChangedEventArgs>? ErrorsChanged;

        /// <summary>
        /// Exception-safe initialization wrapper for all entity forms.
        /// Disables Save while loading, respects ViewToken cancellation on modal close,
        /// and surfaces unexpected DB errors as a toast instead of leaving a blank form.
        /// </summary>
        protected async Task RunInitializeAsync(Func<CancellationToken, Task> initAction, string entityLabel)
        {
            if (_isDisposed || IsInitializing) return;

            IsInitializing = true;
            try
            {
                await initAction(ViewToken);
            }
            catch (OperationCanceledException)
            {
                // Expected if the user closes the modal before hydration finishes.
            }
            catch (Exception ex)
            {
                if (!_isDisposed)
                    _broker.Send(new ToastNotificationMessage(ToastType.Error, $"Failed to load {entityLabel}: {ex.Message}"));
            }
            finally
            {
                if (!_isDisposed)
                    IsInitializing = false;
            }
        }

        protected void ValidateUniqueAsync(DomainEntity entityType, string propertyName, string value, string errorMessage)
        {
            _ = ValidateUniqueCoreAsync(
                propertyName,
                isEmpty: string.IsNullOrWhiteSpace(value),
                emptyMessage: $"{propertyName} is required.",
                checkAsync: token => Orchestrator.IsUniqueAsync(entityType, propertyName, value.Trim(), ExcludeId, token),
                duplicateMessage: errorMessage);
        }

        protected void ValidateUniqueCompositeAsync(
            DomainEntity entityType,
            Dictionary<string, object> properties,
            string errorPropertyName,
            string errorMessage)
        {
            _ = ValidateUniqueCoreAsync(
                errorPropertyName,
                isEmpty: false,
                emptyMessage: null,
                checkAsync: token => Orchestrator.IsUniqueAsync(entityType, properties, ExcludeId, token),
                duplicateMessage: errorMessage);
        }

        /// <summary>Cancels any in-flight debounced uniqueness check for a property (e.g., when cleared).</summary>
        protected void CancelPropertyValidation(string propertyName)
        {
            _propertyValidationVersions.AddOrUpdate(propertyName, 1, (_, v) => v + 1);
            if (_propertyDebounceCts.TryRemove(propertyName, out var prev))
            {
                try { prev.Cancel(); } catch (ObjectDisposedException) { }
            }
        }

        private async Task ValidateUniqueCoreAsync(
            string propertyName,
            bool isEmpty,
            string? emptyMessage,
            Func<CancellationToken, Task<bool>> checkAsync,
            string duplicateMessage)
        {
            if (_isDisposed) return;

            long version = _propertyValidationVersions.AddOrUpdate(propertyName, 1, (_, v) => v + 1);
            var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ViewToken);
            var previousCts = _propertyDebounceCts.AddOrUpdate(propertyName, linkedCts, (_, old) =>
            {
                try { old.Cancel(); } catch (ObjectDisposedException) { }
                return linkedCts;
            });

            ClearError(propertyName);

            if (isEmpty && !string.IsNullOrEmpty(emptyMessage))
            {
                linkedCts.Dispose();
                AddError(propertyName, emptyMessage);
                return;
            }

            IncrementActiveValidation();
            try
            {
                await Task.Delay(300, linkedCts.Token);
                bool isUnique = await checkAsync(linkedCts.Token);

                // Latest-request guard: ignore stale results if user kept typing
                if (!_isDisposed &&
                    !linkedCts.IsCancellationRequested &&
                    _propertyValidationVersions.TryGetValue(propertyName, out var latest) &&
                    latest == version)
                {
                    if (!isUnique)
                        AddError(propertyName, duplicateMessage);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when user keeps typing or closes the modal
            }
            catch (Exception)
            {
                if (!_isDisposed &&
                    _propertyValidationVersions.TryGetValue(propertyName, out var latest) &&
                    latest == version)
                {
                    AddError(propertyName, "Unable to verify uniqueness right now. Please try again.");
                }
            }
            finally
            {
                if (_propertyDebounceCts.TryGetValue(propertyName, out var current) && ReferenceEquals(current, linkedCts))
                    _propertyDebounceCts.TryRemove(propertyName, out _);

                linkedCts.Dispose();
                DecrementActiveValidation();
            }
        }

        private void IncrementActiveValidation()
        {
            if (Interlocked.Increment(ref _activeValidationCount) == 1)
                RunOnUIThread(() => { if (!_isDisposed) IsValidating = true; });
        }

        private void DecrementActiveValidation()
        {
            if (Interlocked.Decrement(ref _activeValidationCount) <= 0)
            {
                Interlocked.Exchange(ref _activeValidationCount, 0);
                RunOnUIThread(() => { if (!_isDisposed) IsValidating = false; });
            }
        }

        protected void AddError(string propertyName, string error)
        {
            RunOnUIThread(() =>
            {
                if (_isDisposed) return;
                _errors[propertyName] = new List<string> { error };
                ErrorsChanged?.Invoke(this, new DataErrorsChangedEventArgs(propertyName));
                SaveCommand.NotifyCanExecuteChanged();
            });
        }

        protected void ClearError(string propertyName)
        {
            RunOnUIThread(() =>
            {
                if (_isDisposed) return;
                if (_errors.Remove(propertyName))
                {
                    ErrorsChanged?.Invoke(this, new DataErrorsChangedEventArgs(propertyName));
                    SaveCommand.NotifyCanExecuteChanged();
                }
            });
        }

        public IEnumerable GetErrors(string? propertyName) =>
            propertyName != null && _errors.TryGetValue(propertyName, out var errors)
                ? errors
                : Enumerable.Empty<string>();

        // --- STANDARDIZED MODAL LIFECYCLE ---
        private bool CanExecuteSave() => !IsInitializing && !IsSaving && !IsValidating && !HasErrors && CanSave();
        private bool CanCancel() => !IsSaving;

        [RelayCommand(CanExecute = nameof(CanExecuteSave))]
        public async Task SaveAsync()
        {
            if (IsInitializing || IsSaving || IsValidating || HasErrors || !CanSave() || _isDisposed)
                return;

            IsSaving = true;
            _broker.Send(new ToggleLoadingMessage(true));
            try
            {
                await ExecuteSaveAsync(ViewToken);
                _broker.Send(new CloseModalMessage());
            }
            catch (OperationCanceledException)
            {
                // Modal closed or operation cancelled mid-flight
            }
            catch (Exception ex)
            {
                _broker.Send(new ToastNotificationMessage(ToastType.Error, $"Save failed: {ex.Message}"));
            }
            finally
            {
                IsSaving = false;
                _broker.Send(new ToggleLoadingMessage(false));
            }
        }

        [RelayCommand]
        public virtual void ClearField(string? propertyName)
        {
            if (string.IsNullOrWhiteSpace(propertyName) || _isDisposed) return;

            var prop = GetType().GetProperty(propertyName);
            if (prop == null || !prop.CanWrite) return;

            if (prop.PropertyType == typeof(string))
                prop.SetValue(this, string.Empty);
            else if (!prop.PropertyType.IsValueType || Nullable.GetUnderlyingType(prop.PropertyType) != null)
                prop.SetValue(this, null);
        }

        [RelayCommand(CanExecute = nameof(CanCancel))]
        public void Cancel() => _broker.Send(new CloseModalMessage());

        public override void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            foreach (var kvp in _propertyDebounceCts)
            {
                try { kvp.Value.Cancel(); } catch (ObjectDisposedException) { }
            }
            _propertyDebounceCts.Clear();

            try { _viewCts.Cancel(); } catch (ObjectDisposedException) { }

            base.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}