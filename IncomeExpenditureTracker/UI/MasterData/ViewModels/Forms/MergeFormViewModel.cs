using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Messaging;
using IncomeExpenditureTracker.Services.Orchestration;
using IncomeExpenditureTracker.UI.Shared;

namespace IncomeExpenditureTracker.UI.MasterData
{
    public partial class MergeFormViewModel : ViewModelBase
    {
        private const int AutoCompleteLimit = 25;

        private readonly IMasterDataOrchestrator _orchestrator;
        private readonly IApplicationBroker _broker;

        // Capture value-type token once so Dispose() never causes ObjectDisposedException on in-flight awaits.
        private readonly CancellationTokenSource _viewCts = new();
        private readonly CancellationToken _viewToken;

        // Coalesces rapid typing in Payee merge mode into a single LIMIT 25 SQLite query.
        private readonly DebounceDispatcher _searchDebounce = new(200);
        private bool _isDisposed;

        public DomainEntity EntityType { get; }
        public int SourceId { get; }
        public string SourceName { get; }

        public string ModalTitle => $"Merge {EntityType}";
        public string HelperText =>
            $"Select the target {EntityType} that '{SourceName}' should be merged into. " +
            "All historical transactions will be safely re-mapped. This action cannot be undone.";

        // Locks Merge while Entity list is hydrating.
        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(ExecuteMergeCommand))]
        private bool _isInitializing;

        // Idempotency lock: disables both Merge and Cancel while the transactional merge is executing.
        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(ExecuteMergeCommand))]
        [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
        private bool _isMerging;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(ExecuteMergeCommand))]
        private string _targetEntityName = string.Empty;

        // O(1) case-insensitive map from AutoComplete target name -> database primary key.
        // Mutated exclusively inside RunOnUIThread so CanMerge() reads are thread-safe.
        private Dictionary<string, int> _targetMap = new(StringComparer.OrdinalIgnoreCase);

        // Single-Reset collection prevents AutoCompleteBox churn during hydration and search updates.
        public RangeObservableCollection<string> AvailableTargets { get; } = new();

        public MergeFormViewModel(
            IMasterDataOrchestrator orchestrator,
            IApplicationBroker broker,
            DomainEntity entityType,
            int sourceId,
            string sourceName)
            : base(broker)
        {
            _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
            _broker = broker ?? throw new ArgumentNullException(nameof(broker));
            _viewToken = _viewCts.Token;

            EntityType = entityType;
            SourceId = sourceId;
            SourceName = sourceName;
        }

        [RelayCommand]
        public async Task InitializeAsync()
        {
            if (_isDisposed || IsInitializing) return;

            // Payees are unbounded (Tier-2): skip full-table scan on modal open and load via debounced SearchPayeesAsync.
            if (EntityType == DomainEntity.Payee)
                return;

            IsInitializing = true;
            try
            {
                if (EntityType == DomainEntity.Entity)
                {
                    var entities = await _orchestrator.GetAllEntitiesAsync(_viewToken);
                    var nextMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

                    foreach (var e in entities.Where(e => e.Id != SourceId && !string.IsNullOrWhiteSpace(e.Name)))
                        nextMap.TryAdd(e.Name.Trim(), e.Id);

                    var sortedNames = nextMap.Keys
                        .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    RunOnUIThread(() =>
                    {
                        if (_isDisposed) return;

                        _targetMap = nextMap;
                        AvailableTargets.ReplaceAll(sortedNames);
                        ExecuteMergeCommand.NotifyCanExecuteChanged();
                    });
                }
            }
            catch (OperationCanceledException)
            {
                // Modal closed during initialization.
            }
            catch (Exception ex)
            {
                if (!_isDisposed)
                    _broker.Send(new ToastNotificationMessage(ToastType.Error, $"Failed to load merge targets: {ex.Message}"));
            }
            finally
            {
                if (!_isDisposed)
                    IsInitializing = false;
            }
        }

        /// <summary>
        /// Triggers a 200ms debounced server-side search when merging Payees.
        /// Entities are already cached in _targetMap, so they require no extra DB calls.
        /// </summary>
        partial void OnTargetEntityNameChanged(string value)
        {
            if (_isDisposed || EntityType != DomainEntity.Payee)
                return;

            var trimmed = value?.Trim() ?? string.Empty;

            if (string.IsNullOrEmpty(trimmed))
            {
                _searchDebounce.CancelPending();
                AvailableTargets.Clear();
                return;
            }

            // User selected an already-loaded suggestion from the dropdown — no need to re-query SQLite.
            if (_targetMap.ContainsKey(trimmed))
            {
                _searchDebounce.CancelPending();
                return;
            }

            SchedulePayeeSearch(trimmed);
        }

        private void SchedulePayeeSearch(string query)
        {
            _searchDebounce.DebounceAsync(async token =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(_viewToken, token);
                var matches = await _orchestrator.SearchPayeesAsync(
                    query,
                    excludeId: SourceId,
                    limit: AutoCompleteLimit,
                    ct: linked.Token);

                if (linked.IsCancellationRequested || _isDisposed)
                    return;

                RunOnUIThread(() =>
                {
                    // Stale-response guard: ignore if user changed the text while SQLite was querying.
                    if (_isDisposed || !string.Equals(TargetEntityName?.Trim(), query, StringComparison.OrdinalIgnoreCase))
                        return;

                    var names = new List<string>(matches.Count);
                    foreach (var payee in matches)
                    {
                        if (string.IsNullOrWhiteSpace(payee.Name)) continue;
                        var cleanName = payee.Name.Trim();
                        _targetMap[cleanName] = payee.Id;
                        names.Add(cleanName);
                    }

                    AvailableTargets.ReplaceAll(names);
                    ExecuteMergeCommand.NotifyCanExecuteChanged();
                });
            });
        }

        private bool CanMerge() =>
            !IsInitializing &&
            !IsMerging &&
            !string.IsNullOrWhiteSpace(TargetEntityName) &&
            _targetMap.ContainsKey(TargetEntityName.Trim());

        private bool CanCancel() => !IsMerging;

        [RelayCommand(CanExecute = nameof(CanMerge))]
        public async Task ExecuteMergeAsync()
        {
            if (IsInitializing || IsMerging || _isDisposed) return;

            var targetName = TargetEntityName.Trim();
            if (!_targetMap.TryGetValue(targetName, out int targetId))
            {
                _broker.Send(new ToastNotificationMessage("Please select a valid target from the list.", NotificationType.Warning));
                return;
            }

            IsMerging = true;
            _broker.Send(new ToggleLoadingMessage(true));
            try
            {
                // MasterDataOrchestrator runs the transactional merge AND broadcasts EntityUpdatedMessage
                // so DataTaxonomyViewModel marks the affected tab(s) dirty automatically.
                if (EntityType == DomainEntity.Payee)
                {
                    await _orchestrator.MergePayeesAsync(targetId, new List<int> { SourceId }, _viewToken);
                }
                else if (EntityType == DomainEntity.Entity)
                {
                    await _orchestrator.MergeEntitiesAsync(SourceId, targetId, _viewToken);
                }

                _broker.Send(new CloseModalMessage());
            }
            catch (OperationCanceledException)
            {
                // Modal closed or cancelled mid-flight; do not show an error toast.
            }
            catch (Exception ex)
            {
                _broker.Send(new ToastNotificationMessage(ToastType.Error, $"Merge failed: {ex.Message}"));
            }
            finally
            {
                IsMerging = false;
                _broker.Send(new ToggleLoadingMessage(false));
            }
        }

        [RelayCommand(CanExecute = nameof(CanCancel))]
        public void Cancel() => _broker.Send(new CloseModalMessage());

        public override void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            _searchDebounce.Dispose();
            try { _viewCts.Cancel(); } catch (ObjectDisposedException) { }

            base.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}