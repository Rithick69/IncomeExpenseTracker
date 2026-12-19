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
    public partial class TagFormViewModel : FormViewModelBase
    {
        // RangeObservableCollection emits a single Reset instead of item-by-item Add notifications.
        public RangeObservableCollection<string> AvailableCategories { get; } = new();
        public RangeObservableCollection<string> AvailableSubCategories { get; } = new();

        // In-memory snapshots populated during InitializeAsync for instant dependent dropdown filtering.
        private List<Category> _allCategories = new();
        private List<SubCategory> _allSubCategories = new();

        private string _name = string.Empty;
        public string Name
        {
            get => _name;
            set
            {
                if (SetProperty(ref _name, value))
                {
                    var check = InputValidator.ValidateTaxonomyName(value, "Tag Name", isRequired: true, maxLength: 60);
                    if (!check.IsValid)
                    {
                        CancelPropertyValidation(nameof(Name));
                        AddError(nameof(Name), check.ErrorMessage!);
                    }
                    else
                    {
                        ValidateUniqueAsync(DomainEntity.Tag, nameof(Name), check.Value, "This Tag name already exists.");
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
                    if (!check.IsValid) AddError(nameof(CategoryName), check.ErrorMessage!);
                    else ClearError(nameof(CategoryName));

                    UpdateDependentSubCategories();
                    ValidateSubCategoryAndHierarchy();
                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        private string _subCategoryName = string.Empty;
        public string SubCategoryName
        {
            get => _subCategoryName;
            set
            {
                if (SetProperty(ref _subCategoryName, value))
                {
                    ValidateSubCategoryAndHierarchy();
                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public TagFormViewModel(IMasterDataOrchestrator orchestrator, IApplicationBroker broker, int? tagId = null)
            : base(orchestrator, broker, tagId)
        {
        }

        [RelayCommand]
        public async Task InitializeAsync()
        {
            try
            {
                // Run master lookups and (only in Update mode) existing Tag fetch concurrently.
                var categoriesTask = Orchestrator.GetAllCategoriesAsync(ViewToken);
                var subCategoriesTask = Orchestrator.GetAllSubCategoriesAsync(ViewToken);
                Task<List<Tag>>? tagsTask = IsUpdateMode
                    ? Orchestrator.GetAllTagsAsync(ViewToken)
                    : null;

                if (tagsTask != null)
                    await Task.WhenAll(categoriesTask, subCategoriesTask, tagsTask);
                else
                    await Task.WhenAll(categoriesTask, subCategoriesTask);

                var categories = categoriesTask.Result;
                var subCategories = subCategoriesTask.Result;
                var existing = tagsTask?.Result.FirstOrDefault(t => t.Id == ExcludeId);

                var categoryNames = categories
                    .Where(c => !string.IsNullOrWhiteSpace(c.Name))
                    .Select(c => c.Name)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                RunOnUIThread(() =>
                {
                    _allCategories = categories;
                    _allSubCategories = subCategories;
                    AvailableCategories.ReplaceAll(categoryNames);

                    if (existing != null)
                    {
                        // Assign backing fields directly so Edit hydration never triggers debounced DB validation.
                        _name = existing.Name ?? string.Empty;

                        if (existing.SubCategoryId.HasValue && existing.SubCategoryId > 0)
                        {
                            var subCat = _allSubCategories.FirstOrDefault(s => s.Id == existing.SubCategoryId.Value);
                            if (subCat != null)
                            {
                                var cat = _allCategories.FirstOrDefault(c => c.Id == subCat.CategoryId);
                                _categoryName = cat?.Name ?? string.Empty;
                                _subCategoryName = subCat.Name ?? string.Empty;
                            }
                        }

                        OnPropertyChanged(nameof(Name));
                        OnPropertyChanged(nameof(CategoryName));
                        OnPropertyChanged(nameof(SubCategoryName));
                    }

                    UpdateDependentSubCategories();
                    SaveCommand.NotifyCanExecuteChanged();
                });
            }
            catch (OperationCanceledException) { /* Modal closed during init */ }
        }

        // --- DEPENDENT DROPDOWN & HIERARCHY VALIDATION ---

        private void UpdateDependentSubCategories()
        {
            IEnumerable<string> matchingNames;

            if (string.IsNullOrWhiteSpace(CategoryName))
            {
                // When no Category is selected, offer unattached (floating) SubCategories.
                matchingNames = _allSubCategories
                    .Where(sub => !sub.CategoryId.HasValue || sub.CategoryId.Value == 0)
                    .Select(sub => sub.Name);
            }
            else
            {
                var trimmedCat = CategoryName.Trim();
                var selectedCat = _allCategories.FirstOrDefault(c =>
                    !string.IsNullOrWhiteSpace(c.Name) &&
                    c.Name.Trim().Equals(trimmedCat, StringComparison.OrdinalIgnoreCase));

                // If the user typed a brand-new Category name, available subcategories stay empty.
                matchingNames = selectedCat != null
                    ? _allSubCategories.Where(sub => sub.CategoryId == selectedCat.Id).Select(sub => sub.Name)
                    : Enumerable.Empty<string>();
            }

            AvailableSubCategories.ReplaceAll(matchingNames
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase));
        }

        private void ValidateSubCategoryAndHierarchy()
        {
            // Hierarchy rule: a Tag cannot point to a Category directly without a SubCategory bridge.
            if (!string.IsNullOrWhiteSpace(CategoryName) && string.IsNullOrWhiteSpace(SubCategoryName))
            {
                AddError(nameof(SubCategoryName), "Sub-Category is required when a Category is selected.");
                return;
            }

            var check = InputValidator.ValidateTaxonomyName(SubCategoryName, "Sub-Category", isRequired: false, maxLength: 60);
            if (!check.IsValid) AddError(nameof(SubCategoryName), check.ErrorMessage!);
            else ClearError(nameof(SubCategoryName));
        }

        // --- BASE CLASS OVERRIDES ---

        protected override bool CanSave()
        {
            if (string.IsNullOrWhiteSpace(Name))
                return false;

            // Block saving if Category is set without a SubCategory.
            bool hasCategory = !string.IsNullOrWhiteSpace(CategoryName);
            bool hasSubCategory = !string.IsNullOrWhiteSpace(SubCategoryName);
            return !(hasCategory && !hasSubCategory);
        }

        protected override async Task ExecuteSaveAsync(CancellationToken ct)
        {
            int? categoryId = null;
            if (!string.IsNullOrWhiteSpace(CategoryName))
            {
                categoryId = await Orchestrator.GetOrCreateCategoryAsync(CategoryName.Trim(), ct);
            }

            int? subId = null;
            if (!string.IsNullOrWhiteSpace(SubCategoryName))
            {
                subId = await Orchestrator.GetOrCreateSubCategoryAsync(SubCategoryName.Trim(), categoryId, ct);
            }

            var trimmedName = Name.Trim();

            // MasterDataOrchestrator already broadcasts EntityUpdatedMessage / EntitySavedMessage.
            if (IsUpdateMode)
                await Orchestrator.UpdateTagAsync(ExcludeId ?? 0, trimmedName, subId, ct);
            else
                await Orchestrator.GetOrCreateTagAsync(trimmedName, subId, ct);
        }
    }
}