using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Messaging;
using IncomeExpenditureTracker.Services.Orchestration;
using IncomeExpenditureTracker.UI.Shared;

namespace IncomeExpenditureTracker.UI.MasterData
{
    public partial class PayeeFormViewModel : FormViewModelBase
    {
        private string _name = string.Empty;
        private bool _defaultIncomeSource;

        public string Name
        {
            get => _name;
            set
            {
                if (SetProperty(ref _name, value))
                {
                    // 1. Fast client-side check before scheduling a SQLite uniqueness query.
                    var check = InputValidator.ValidateTaxonomyName(value, "Payee Name", isRequired: true, maxLength: 60);
                    if (!check.IsValid)
                    {
                        // Cancel any in-flight DB check from a previous keystroke so stale results cannot clear this error.
                        CancelPropertyValidation(nameof(Name));
                        AddError(nameof(Name), check.ErrorMessage!);
                    }
                    else
                    {
                        // 2. Debounced server-side uniqueness check (FormViewModelBase locks Save while validating).
                        ValidateUniqueAsync(DomainEntity.Payee, nameof(Name), check.Value, "This Payee name already exists.");
                    }

                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public bool DefaultIncomeSource
        {
            get => _defaultIncomeSource;
            set
            {
                if (SetProperty(ref _defaultIncomeSource, value))
                {
                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public PayeeFormViewModel(IMasterDataOrchestrator orchestrator, IApplicationBroker broker, int? payeeId = null)
            : base(orchestrator, broker, payeeId)
        {
        }

        [RelayCommand]
        public async Task InitializeAsync()
        {
            if (!IsUpdateMode) return;

            try
            {
                var allPayees = await Orchestrator.GetAllPayeesAsync(ViewToken);
                var existing = allPayees.FirstOrDefault(p => p.Id == ExcludeId);

                if (existing != null)
                {
                    RunOnUIThread(() =>
                    {
                        // Set backing fields directly so opening Edit mode does not trigger debounced DB validation.
                        _name = existing.Name ?? string.Empty;
                        _defaultIncomeSource = existing.IsDefaultIncomeSource;

                        OnPropertyChanged(nameof(Name));
                        OnPropertyChanged(nameof(DefaultIncomeSource));
                        SaveCommand.NotifyCanExecuteChanged();
                    });
                }
            }
            catch (OperationCanceledException) { /* Modal closed during init */ }
        }

        // Base class CanExecuteSave() already enforces !IsSaving && !IsValidating && !HasErrors.
        protected override bool CanSave() => !string.IsNullOrWhiteSpace(Name);

        protected override async Task ExecuteSaveAsync(CancellationToken ct)
        {
            var payee = new Payee
            {
                Id = ExcludeId ?? 0,
                Name = Name.Trim(),
                IsDefaultIncomeSource = DefaultIncomeSource
            };

            // MasterDataOrchestrator already broadcasts EntityUpdatedMessage / EntitySavedMessage.
            if (IsUpdateMode)
                await Orchestrator.UpdatePayeeAsync(payee, ct);
            else
                await Orchestrator.CreatePayeeAsync(payee, ct);
        }
    }
}