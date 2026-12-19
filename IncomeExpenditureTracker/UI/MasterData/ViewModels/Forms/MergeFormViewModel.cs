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
        private readonly IMasterDataOrchestrator _orchestrator;
        private readonly IApplicationBroker _broker;

        // Capture value-type token once so Dispose() never causes ObjectDisposedException on in-flight awaits.
        private readonly CancellationTokenSource _viewCts = new();
        private readonly CancellationToken _viewToken;
        private bool _isDisposed;

        public DomainEntity EntityType { get; }
        public int SourceId { get; }
        public string SourceName { get; }

        public string ModalTitle => $"Merge {EntityType}";
        public string HelperText =>
            $"Select the target {EntityType} that '{SourceName}' should be merged into. " +
            "All historical transactions will be safely re-mapped. This action cannot be undone.";

        // Idempotency lock: disables both Merge and Cancel while the transactional merge is executing.
        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(ExecuteMergeCommand))]
        [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
        private bool _isMerging;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(ExecuteMergeCommand))]
        private string _targetEntityName = string.Empty;

        // O(1) case-insensitive map from AutoComplete target name -> database primary key.
        private Dictionary<string, int> _targetMap = new(StringComparer.OrdinalIgnoreCase);

        // Single-Reset collection prevents AutoCompleteBox churn during hydration.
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
            try
            {
                var nextMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

                if (EntityType == DomainEntity.Payee)
                {
                    var payees = await _orchestrator.GetAllPayeesAsync(_viewToken);
                    foreach (var p in payees.Where(p => p.Id != SourceId && !string.IsNullOrWhiteSpace(p.Name)))
                    {
                        nextMap.TryAdd(p.Name.Trim(), p.Id);
                    }
                }
                else if (EntityType == DomainEntity.Entity)
                {
                    var entities = await _orchestrator.GetAllEntitiesAsync(_viewToken);
                    foreach (var e in entities.Where(e => e.Id != SourceId && !string.IsNullOrWhiteSpace(e.Name)))
                    {
                        nextMap.TryAdd(e.Name.Trim(), e.Id);
                    }
                }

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
            catch (OperationCanceledException) { /* Modal closed during init */ }
        }

        private bool CanMerge() =>
            !IsMerging &&
            !string.IsNullOrWhiteSpace(TargetEntityName) &&
            _targetMap.ContainsKey(TargetEntityName.Trim());

        private bool CanCancel() => !IsMerging;

        [RelayCommand(CanExecute = nameof(CanMerge))]
        public async Task ExecuteMergeAsync()
        {
            if (IsMerging || _isDisposed) return;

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
                // so DataTaxonomyViewModel marks the affected tab(s) dirty automatically (no duplicate sends here).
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

            try { _viewCts.Cancel(); } catch (ObjectDisposedException) { }
            base.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}