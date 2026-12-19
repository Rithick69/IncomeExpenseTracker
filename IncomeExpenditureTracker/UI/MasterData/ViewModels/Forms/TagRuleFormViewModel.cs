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
    public partial class TagRuleFormViewModel : FormViewModelBase
    {
        public RangeObservableCollection<string> AvailableTags { get; } = new();

        // Fast O(1) lookup from Tag Name -> Tag Id built once during InitializeAsync.
        private Dictionary<string, int> _tagIdsByName = new(StringComparer.OrdinalIgnoreCase);

        private string _tagName = string.Empty;
        public string TagName
        {
            get => _tagName;
            set
            {
                if (SetProperty(ref _tagName, value))
                {
                    ValidateTagSelection();
                    TriggerCompositeValidation();
                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        private string _keyword = string.Empty;
        public string Keyword
        {
            get => _keyword;
            set
            {
                if (SetProperty(ref _keyword, value))
                {
                    // Keywords can contain bank narration punctuation (e.g., "/", "-", "&"),
                    // so ValidateText is used instead of ValidateTaxonomyName.
                    var check = InputValidator.ValidateText(value, "Keyword", isRequired: true, minLength: 1, maxLength: 100, allowNewlines: false);
                    if (!check.IsValid)
                    {
                        CancelPropertyValidation(nameof(Keyword));
                        AddError(nameof(Keyword), check.ErrorMessage!);
                    }
                    else
                    {
                        ClearError(nameof(Keyword));
                        TriggerCompositeValidation();
                    }

                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public TagRuleFormViewModel(IMasterDataOrchestrator orchestrator, IApplicationBroker broker, int? tagRuleId = null)
            : base(orchestrator, broker, tagRuleId)
        {
        }

        [RelayCommand]
        public async Task InitializeAsync()
        {
            try
            {
                // Fetch Tags and (only in Update mode) existing TagRules concurrently.
                var tagsTask = Orchestrator.GetAllTagsWithHierarchyAsync(ViewToken);
                Task<IEnumerable<TagRuleHierarchyDto>>? rulesTask = IsUpdateMode
                    ? Orchestrator.GetAllTagRulesWithHierarchyAsync(ViewToken)
                    : null;

                if (rulesTask != null)
                    await Task.WhenAll(tagsTask, rulesTask);
                else
                    await tagsTask;

                var tagMap = tagsTask.Result
                    .Where(t => !string.IsNullOrWhiteSpace(t.TagName))
                    .GroupBy(t => t.TagName.Trim(), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().TagId, StringComparer.OrdinalIgnoreCase);

                var tagNames = tagMap.Keys
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var existing = rulesTask?.Result.FirstOrDefault(r => r.TagRuleId == ExcludeId);

                RunOnUIThread(() =>
                {
                    _tagIdsByName = tagMap;
                    AvailableTags.ReplaceAll(tagNames);

                    if (existing != null)
                    {
                        // Bypass setters so Edit hydration does not trigger debounced composite validation.
                        _keyword = existing.Keyword ?? string.Empty;
                        _tagName = existing.TagName ?? string.Empty;

                        OnPropertyChanged(nameof(Keyword));
                        OnPropertyChanged(nameof(TagName));
                    }

                    SaveCommand.NotifyCanExecuteChanged();
                });
            }
            catch (OperationCanceledException) { /* Modal closed during init */ }
        }

        // --- VALIDATION HELPERS ---

        private void ValidateTagSelection()
        {
            if (string.IsNullOrWhiteSpace(TagName))
            {
                AddError(nameof(TagName), "Target Tag is required.");
                return;
            }

            if (!_tagIdsByName.ContainsKey(TagName.Trim()))
            {
                AddError(nameof(TagName), "Please select an existing Tag from the list.");
                return;
            }

            ClearError(nameof(TagName));
        }

        private void TriggerCompositeValidation()
        {
            if (string.IsNullOrWhiteSpace(Keyword) || string.IsNullOrWhiteSpace(TagName))
            {
                CancelPropertyValidation(nameof(Keyword));
                return;
            }

            if (!_tagIdsByName.TryGetValue(TagName.Trim(), out int targetTagId))
            {
                CancelPropertyValidation(nameof(Keyword));
                return;
            }

            // Normalize Keyword to UPPERCASE to match how TagService stores TagRules in SQLite.
            var props = new Dictionary<string, object>
            {
                { "Keyword", Keyword.Trim().ToUpperInvariant() },
                { "TagId", targetTagId }
            };

            ValidateUniqueCompositeAsync(
                DomainEntity.TagRule,
                props,
                nameof(Keyword),
                "This Keyword is already mapped to this exact Tag.");
        }

        // --- BASE CLASS OVERRIDES ---

        protected override bool CanSave() =>
            !string.IsNullOrWhiteSpace(Keyword) &&
            !string.IsNullOrWhiteSpace(TagName) &&
            _tagIdsByName.ContainsKey(TagName.Trim());

        protected override async Task ExecuteSaveAsync(CancellationToken ct)
        {
            if (!_tagIdsByName.TryGetValue(TagName.Trim(), out int targetTagId))
                throw new InvalidOperationException("You must select a valid, existing Tag for this rule.");

            var normalizedKeyword = Keyword.Trim();

            // MasterDataOrchestrator already broadcasts EntityUpdatedMessage / EntitySavedMessage.
            if (IsUpdateMode)
                await Orchestrator.UpdateTagRuleAsync(ExcludeId ?? 0, normalizedKeyword, targetTagId, ct);
            else
                await Orchestrator.AddTagRuleAsync(normalizedKeyword, targetTagId, ct);
        }
    }
}