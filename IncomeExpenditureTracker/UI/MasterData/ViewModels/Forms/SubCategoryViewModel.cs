using System;
using System.Collections.Generic;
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
    public partial class SubCategoryFormViewModel : FormViewModelBase
    {
        // RangeObservableCollection emits a single Reset instead of N Add events when hydrating AutoCompleteBox.
        public RangeObservableCollection<string> AvailableCategories { get; } = new();

        // Fast O(1) lookup from Category Name -> Category Id built from GetAllCategoriesAsync
        // (fixes previous bug where Categories with 0 existing subcategories failed to resolve).
        private Dictionary<string, int> _categoryIdsByName = new(StringComparer.OrdinalIgnoreCase);

        // --- FORM FIELDS ---
        private string _name = string.Empty;
        public string Name
        {
            get => _name;
            set
            {
                if (SetProperty(ref _name, value))
                {
                    var check = InputValidator.ValidateTaxonomyName(value, "SubCategory Name", isRequired: true, maxLength: 60);
                    if (!check.IsValid)
                    {
                        CancelPropertyValidation(nameof(Name));
                        AddError(nameof(Name), check.ErrorMessage!);
                    }
                    else
                    {
                        ClearError(nameof(Name));
                        TriggerCompositeValidation();
                    }

                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        private string _categoryName = string.Empty;
        public string CategoryName
        {
            get => _categoryName;
            set
            {
                if (SetProperty(ref _categoryName, value))
                {
                    var check = InputValidator.ValidateTaxonomyName(value, "Category", isRequired: false, maxLength: 60);
                    if (!check.IsValid)
                    {
                        AddError(nameof(CategoryName), check.ErrorMessage!);
                    }
                    else
                    {
                        ClearError(nameof(CategoryName));
                        TriggerCompositeValidation();
                    }

                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public SubCategoryFormViewModel(IMasterDataOrchestrator orchestrator, IApplicationBroker broker, int? subCategoryId = null)
            : base(orchestrator, broker, subCategoryId)
        {
        }

        [RelayCommand]
        public Task InitializeAsync() => RunInitializeAsync(async ct =>
        {
            try
            {
                // Run Category list fetch and (only in Update mode) SubCategory hydration concurrently.
                var categoriesTask = Orchestrator.GetAllCategoriesAsync(ViewToken);
                Task<IEnumerable<SubCategoryHierarchyDto>>? subCategoriesTask = IsUpdateMode
                    ? Orchestrator.GetAllSubCategoriesWithHierarchyAsync(ViewToken)
                    : null;

                if (subCategoriesTask != null)
                    await Task.WhenAll(categoriesTask, subCategoriesTask);
                else
                    await categoriesTask;

                var categories = categoriesTask.Result;
                var categoryMap = categories
                    .Where(c => !string.IsNullOrWhiteSpace(c.Name))
                    .GroupBy(c => c.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

                var categoryNames = categoryMap.Keys
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var existing = subCategoriesTask?.Result
                    .FirstOrDefault(s => s.SubCategoryId == ExcludeId);

                RunOnUIThread(() =>
                {
                    _categoryIdsByName = categoryMap;
                    AvailableCategories.ReplaceAll(categoryNames);

                    if (existing != null)
                    {
                        // Assign both backing fields directly so loading existing values does not fire composite DB validation.
                        _name = existing.SubCategoryName ?? string.Empty;
                        _categoryName = existing.CategoryName ?? string.Empty;

                        OnPropertyChanged(nameof(Name));
                        OnPropertyChanged(nameof(CategoryName));
                    }

                    SaveCommand.NotifyCanExecuteChanged();
                });
            }
            catch (OperationCanceledException) { /* Modal closed during init */ }
        }, "SubCategory");

        // --- COMPOSITE VALIDATION ENGINE: UNIQUE(Name, CategoryId) ---
        private void TriggerCompositeValidation()
        {
            if (string.IsNullOrWhiteSpace(Name))
            {
                CancelPropertyValidation(nameof(Name));
                return;
            }

            if (string.IsNullOrWhiteSpace(CategoryName))
            {
                // No parent category chosen; cancel any pending composite check and clear duplicate error.
                CancelPropertyValidation(nameof(Name));
                ClearError(nameof(Name));
                return;
            }

            if (!_categoryIdsByName.TryGetValue(CategoryName.Trim(), out int targetCategoryId))
            {
                // User typed a brand-new Category that does not exist yet in SQLite,
                // so a (Name, CategoryId) duplicate is impossible.
                CancelPropertyValidation(nameof(Name));
                ClearError(nameof(Name));
                return;
            }

            var props = new Dictionary<string, object>
            {
                { "Name", Name.Trim() },
                { "CategoryId", targetCategoryId }
            };

            ValidateUniqueCompositeAsync(
                DomainEntity.SubCategory,
                props,
                nameof(Name),
                "This SubCategory already exists under the selected Category.");
        }

        protected override bool CanSave() => !string.IsNullOrWhiteSpace(Name);

        protected override async Task ExecuteSaveAsync(CancellationToken ct)
        {
            int? categoryId = null;
            if (!string.IsNullOrWhiteSpace(CategoryName))
            {
                // Resolve or create the parent Category from the AutoCompleteBox value.
                categoryId = await Orchestrator.GetOrCreateCategoryAsync(CategoryName.Trim(), ct);
            }

            var subCategory = new SubCategory
            {
                Id = ExcludeId ?? 0,
                Name = Name.Trim(),
                CategoryId = categoryId
            };

            // MasterDataOrchestrator already broadcasts EntityUpdatedMessage / EntitySavedMessage.
            if (IsUpdateMode)
                await Orchestrator.UpdateSubCategoryAsync(subCategory, ct);
            else
                await Orchestrator.GetOrCreateSubCategoryAsync(subCategory.Name, subCategory.CategoryId, ct);
        }
    }
}