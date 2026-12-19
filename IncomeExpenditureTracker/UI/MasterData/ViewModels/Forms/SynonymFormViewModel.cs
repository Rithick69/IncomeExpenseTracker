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
    public partial class SynonymFormViewModel : FormViewModelBase
    {
        private static readonly string[] DefaultCategories = { "METADATA", "TRANSACTION" };

        // Preserves learned Priority during Update so editing a Synonym does not reset Priority to 0.
        private int _existingPriority = 1;

        public RangeObservableCollection<string> AvailableCategoryTypes { get; } = new();
        public RangeObservableCollection<string> AvailableFieldTypes { get; } = new();

        private string _categoryTypeName = string.Empty;
        public string CategoryTypeName
        {
            get => _categoryTypeName;
            set
            {
                if (SetProperty(ref _categoryTypeName, value))
                {
                    UpdateDependentFieldTypes(preserveExistingWithoutValidation: false);
                    TriggerCompositeValidation();
                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        private string _fieldType = string.Empty;
        public string FieldType
        {
            get => _fieldType;
            set
            {
                if (SetProperty(ref _fieldType, value))
                {
                    TriggerCompositeValidation();
                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        private string _synonymName = string.Empty;
        public string SynonymName
        {
            get => _synonymName;
            set
            {
                if (SetProperty(ref _synonymName, value))
                {
                    // Header synonyms can include bank punctuation (e.g., "A/C No.", "Dr/Cr"),
                    // so ValidateText is used rather than ValidateTaxonomyName.
                    var check = InputValidator.ValidateText(value, "Synonym Name", isRequired: true, minLength: 1, maxLength: 100, allowNewlines: false);
                    if (!check.IsValid)
                    {
                        CancelPropertyValidation(nameof(SynonymName));
                        AddError(nameof(SynonymName), check.ErrorMessage!);
                    }
                    else
                    {
                        ClearError(nameof(SynonymName));
                        TriggerCompositeValidation();
                    }

                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public SynonymFormViewModel(IMasterDataOrchestrator orchestrator, IApplicationBroker broker, int? synonymId = null)
            : base(orchestrator, broker, synonymId)
        {
        }

        [RelayCommand]
        public async Task InitializeAsync()
        {
            try
            {
                // In Create mode we don't need a full-table scan: Category types are fixed domain groups.
                // Only query the existing record when opening in Update mode.
                SynonymsHierarchyDto? existing = null;
                var categorySet = new HashSet<string>(DefaultCategories, StringComparer.OrdinalIgnoreCase);

                if (IsUpdateMode)
                {
                    var allSynonyms = await Orchestrator.GetAllSynonymsWithHierarchyAsync(ViewToken);
                    existing = allSynonyms.FirstOrDefault(s => s.SynonymsId == ExcludeId);

                    foreach (var cat in allSynonyms.Where(s => !string.IsNullOrWhiteSpace(s.CategoryName)).Select(s => s.CategoryName!))
                        categorySet.Add(cat.Trim());
                }

                var orderedCategories = categorySet.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();

                RunOnUIThread(() =>
                {
                    AvailableCategoryTypes.ReplaceAll(orderedCategories);

                    if (existing != null)
                    {
                        _existingPriority = existing.Priority;

                        // Assign backing fields directly so Edit hydration never triggers debounced DB validation.
                        _synonymName = existing.SynonymName ?? string.Empty;
                        _categoryTypeName = existing.CategoryName ?? string.Empty;
                        _fieldType = existing.FieldType ?? string.Empty;

                        OnPropertyChanged(nameof(SynonymName));
                        OnPropertyChanged(nameof(CategoryTypeName));

                        UpdateDependentFieldTypes(preserveExistingWithoutValidation: true);
                        OnPropertyChanged(nameof(FieldType));
                    }

                    SaveCommand.NotifyCanExecuteChanged();
                });
            }
            catch (OperationCanceledException) { /* Modal closed during init */ }
        }

        private void TriggerCompositeValidation()
        {
            if (string.IsNullOrWhiteSpace(SynonymName) ||
                string.IsNullOrWhiteSpace(FieldType) ||
                string.IsNullOrWhiteSpace(CategoryTypeName))
            {
                CancelPropertyValidation(nameof(SynonymName));
                return;
            }

            var props = new Dictionary<string, object>
            {
                { "Synonym", SynonymName.Trim() },
                { "FieldType", FieldType.Trim() },
                { "Category", CategoryTypeName.Trim().ToUpperInvariant() }
            };

            ValidateUniqueCompositeAsync(
                DomainEntity.Synonym,
                props,
                nameof(SynonymName),
                "This exact Synonym, Field Type, and Category Type combination already exists.");
        }

        private void UpdateDependentFieldTypes(bool preserveExistingWithoutValidation)
        {
            RunOnUIThread(() =>
            {
                // Preserve current selection before replacing ItemsSource (ComboBox TwoWay binding may clear it).
                var currentFieldType = _fieldType;
                var nextFields = new List<string>();

                if (string.Equals(_categoryTypeName, "METADATA", StringComparison.OrdinalIgnoreCase))
                {
                    nextFields.AddRange(Enum.GetNames(typeof(MetadataField)));
                }
                else if (string.Equals(_categoryTypeName, "TRANSACTION", StringComparison.OrdinalIgnoreCase))
                {
                    nextFields.AddRange(Enum.GetNames(typeof(TransactionColumnField)));
                }

                AvailableFieldTypes.ReplaceAll(nextFields);

                var resolvedField = !string.IsNullOrEmpty(currentFieldType) &&
                                    nextFields.Contains(currentFieldType, StringComparer.OrdinalIgnoreCase)
                    ? nextFields.First(f => f.Equals(currentFieldType, StringComparison.OrdinalIgnoreCase))
                    : string.Empty;

                if (preserveExistingWithoutValidation)
                {
                    _fieldType = resolvedField;
                    OnPropertyChanged(nameof(FieldType));
                }
                else
                {
                    FieldType = resolvedField;
                }
            });
        }

        protected override bool CanSave() =>
            !string.IsNullOrWhiteSpace(SynonymName) &&
            !string.IsNullOrWhiteSpace(FieldType) &&
            !string.IsNullOrWhiteSpace(CategoryTypeName);

        protected override async Task ExecuteSaveAsync(CancellationToken ct)
        {
            var synonym = new Synonyms
            {
                Id = ExcludeId ?? 0,
                Synonym = SynonymName.Trim(),
                FieldType = FieldType.Trim(),
                Category = CategoryTypeName.Trim().ToUpperInvariant(),
                Priority = _existingPriority
            };

            // MasterDataOrchestrator already broadcasts EntityUpdatedMessage / EntitySavedMessage.
            if (IsUpdateMode)
                await Orchestrator.UpdateSynonymAsync(synonym, ct);
            else
                await Orchestrator.AddSynonymAsync(synonym, ct);
        }
    }
}