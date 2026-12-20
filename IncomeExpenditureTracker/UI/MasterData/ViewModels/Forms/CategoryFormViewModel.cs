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
    public partial class CategoryFormViewModel : FormViewModelBase
    {
        private string _name = string.Empty;
        public string Name
        {
            get => _name;
            set
            {
                if (SetProperty(ref _name, value))
                {
                    // 1. Run instant client-side validation (length, control chars, disallowed symbols)
                    // before hitting SQLite with a debounced uniqueness query.
                    var check = InputValidator.ValidateTaxonomyName(value, "Category Name", isRequired: true, maxLength: 60);
                    if (!check.IsValid)
                    {
                        // Cancel any in-flight DB check from an earlier keystroke so stale results cannot overwrite this error.
                        CancelPropertyValidation(nameof(Name));
                        AddError(nameof(Name), check.ErrorMessage!);
                    }
                    else
                    {
                        // 2. Debounced server-side uniqueness check (base class disables Save while validating).
                        ValidateUniqueAsync(DomainEntity.Category, nameof(Name), check.Value, "This Category name already exists.");
                    }

                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public CategoryFormViewModel(IMasterDataOrchestrator orchestrator, IApplicationBroker broker, int? categoryId = null)
            : base(orchestrator, broker, categoryId)
        {
        }

        [RelayCommand]
        public Task InitializeAsync() => RunInitializeAsync(async ct =>
        {
            if (!IsUpdateMode) return;

            try
            {
                // Use ViewToken (captured safely in FormViewModelBase) so closing the modal aborts cleanly.
                var allCategories = await Orchestrator.GetAllCategoriesAsync(ViewToken);
                var existing = allCategories.FirstOrDefault(c => c.Id == ExcludeId);

                if (existing != null)
                {
                    RunOnUIThread(() =>
                    {
                        // Assign backing field directly so loading existing data does not trigger debounced validation.
                        _name = existing.Name ?? string.Empty;
                        OnPropertyChanged(nameof(Name));
                        SaveCommand.NotifyCanExecuteChanged();
                    });
                }
            }
            catch (OperationCanceledException) { /* Modal closed during init */ }
        }, "Category");

        // Base class CanExecuteSave() already enforces !IsSaving && !IsValidating && !HasErrors.
        protected override bool CanSave() => !string.IsNullOrWhiteSpace(Name);

        protected override async Task ExecuteSaveAsync(CancellationToken ct)
        {
            var category = new Category
            {
                Id = ExcludeId ?? 0,
                Name = Name.Trim()
            };

            // MasterDataOrchestrator already broadcasts EntityUpdatedMessage / EntitySavedMessage.
            if (IsUpdateMode)
                await Orchestrator.UpdateCategoryAsync(category, ct);
            else
                await Orchestrator.GetOrCreateCategoryAsync(category.Name, ct);
        }
    }
}