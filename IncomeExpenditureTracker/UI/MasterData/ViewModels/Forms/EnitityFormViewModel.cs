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
    public partial class EntityFormViewModel : FormViewModelBase
    {
        private string _name = string.Empty;
        private string _country = string.Empty;

        public string Name
        {
            get => _name;
            set
            {
                if (SetProperty(ref _name, value))
                {
                    var check = InputValidator.ValidateTaxonomyName(value, "Institution Name", isRequired: true, maxLength: 60);
                    if (!check.IsValid)
                    {
                        CancelPropertyValidation(nameof(Name));
                        AddError(nameof(Name), check.ErrorMessage!);
                    }
                    else
                    {
                        ValidateUniqueAsync(DomainEntity.Entity, nameof(Name), check.Value, "This Institution name already exists.");
                    }

                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public string Country
        {
            get => _country;
            set
            {
                if (SetProperty(ref _country, value))
                {
                    var check = InputValidator.ValidateTaxonomyName(value, "Country", isRequired: false, maxLength: 60);
                    if (!check.IsValid) AddError(nameof(Country), check.ErrorMessage!);
                    else ClearError(nameof(Country));

                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public EntityFormViewModel(IMasterDataOrchestrator orchestrator, IApplicationBroker broker, int? entityId = null)
            : base(orchestrator, broker, entityId)
        {
        }

        [RelayCommand]
        public Task InitializeAsync() => RunInitializeAsync(async ct =>
        {
            if (!IsUpdateMode) return;

            try
            {
                var allEntities = await Orchestrator.GetAllEntitiesAsync(ViewToken);
                var existing = allEntities.FirstOrDefault(e => e.Id == ExcludeId);

                if (existing != null)
                {
                    RunOnUIThread(() =>
                    {
                        // Populate backing fields directly to avoid triggering validation on initial hydration.
                        _name = existing.Name ?? string.Empty;
                        _country = existing.Country ?? string.Empty;

                        OnPropertyChanged(nameof(Name));
                        OnPropertyChanged(nameof(Country));
                        SaveCommand.NotifyCanExecuteChanged();
                    });
                }
            }
            catch (OperationCanceledException) { /* Modal closed during init */ }
        }, "Entity");

        protected override bool CanSave() => !string.IsNullOrWhiteSpace(Name);

        protected override async Task ExecuteSaveAsync(CancellationToken ct)
        {
            var trimmedName = Name.Trim();
            var trimmedCountry = string.IsNullOrWhiteSpace(Country) ? string.Empty : Country.Trim();

            if (IsUpdateMode)
            {
                var entity = new Entity
                {
                    Id = ExcludeId ?? 0,
                    Name = trimmedName,
                    Country = trimmedCountry
                };
                await Orchestrator.UpdateEntityAsync(entity, ct);
            }
            else
            {
                // GetOrCreateEntityAsync only accepts Name; if the user supplied a Country,
                // persist it immediately so it is not silently discarded on Create.
                int newEntityId = await Orchestrator.GetOrCreateEntityAsync(
                    trimmedName,
                    string.IsNullOrEmpty(trimmedCountry) ? null : trimmedCountry,
                    ct);

                if (!string.IsNullOrEmpty(trimmedCountry))
                {
                    await Orchestrator.UpdateEntityAsync(new Entity
                    {
                        Id = newEntityId,
                        Name = trimmedName,
                        Country = trimmedCountry
                    }, ct);
                }
            }
        }
    }
}