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
        private const int AutoCompleteLimit = 25;

        // Coalesces rapid typing in the Tag AutoCompleteBox into a single LIMIT 25 SQLite query.
        private readonly DebounceDispatcher _tagSearchDebounce = new(200);

        public RangeObservableCollection<string> AvailableTags { get; } = new();

        // Holds only the currently matched autocomplete suggestions (plus the existing Tag in Update mode).
        private readonly Dictionary<string, int> _tagIdsByName = new(StringComparer.OrdinalIgnoreCase);

        private string _tagName = string.Empty;
        public string TagName
        {
            get => _tagName;
            set
            {
                if (SetProperty(ref _tagName, value))
                {
                    var trimmed = value?.Trim() ?? string.Empty;

                    if (string.IsNullOrEmpty(trimmed))
                    {
                        _tagSearchDebounce.CancelPending();
                        AvailableTags.Clear();
                        AddError(nameof(TagName), "Target Tag is required.");
                        CancelPropertyValidation(nameof(Keyword));
                    }
                    else if (_tagIdsByName.ContainsKey(trimmed))
                    {
                        // User selected a known suggestion from the dropdown — validate immediately with zero extra DB search.
                        _tagSearchDebounce.CancelPending();
                        ClearError(nameof(TagName));
                        TriggerCompositeValidation();
                    }
                    else
                    {
                        // User is still typing — debounce a lightweight LIMIT 25 server-side search.
                        ClearError(nameof(TagName));
                        CancelPropertyValidation(nameof(Keyword));
                        ScheduleTagSearch(trimmed);
                    }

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
        public Task InitializeAsync() => RunInitializeAsync(async ct =>
        {
            // Zero GetAll* scans: Create mode needs 0 DB queries; Update mode fetches only 1 row by PK.
            if (!IsUpdateMode) return;

            var existing = await Orchestrator.GetTagRuleByIdAsync(ExcludeId!.Value, ct);
            if (existing == null) return;

            RunOnUIThread(() =>
            {
                if (!string.IsNullOrWhiteSpace(existing.TagName))
                {
                    var trimmedTag = existing.TagName.Trim();
                    _tagIdsByName[trimmedTag] = existing.TagId;
                    AvailableTags.ReplaceAll(new[] { trimmedTag });
                }

                // Bypass setters so Edit hydration does not trigger debounced search or validation.
                _keyword = existing.Keyword ?? string.Empty;
                _tagName = existing.TagName ?? string.Empty;

                OnPropertyChanged(nameof(Keyword));
                OnPropertyChanged(nameof(TagName));
                SaveCommand.NotifyCanExecuteChanged();
            });
        }, "Tag Rule");

        // --- DEBOUNCED SERVER-SIDE AUTOCOMPLETE ---

        private void ScheduleTagSearch(string query)
        {
            _tagSearchDebounce.DebounceAsync(async token =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ViewToken, token);
                var matches = await Orchestrator.SearchTagsAsync(query, AutoCompleteLimit, linked.Token);

                if (linked.IsCancellationRequested) return;

                RunOnUIThread(() =>
                {
                    // Guard against stale results if the user changed TagName while the query was in flight.
                    if (!string.Equals(TagName?.Trim(), query, StringComparison.OrdinalIgnoreCase))
                        return;

                    var names = new List<string>(matches.Count);
                    foreach (var tag in matches)
                    {
                        if (string.IsNullOrWhiteSpace(tag.Name)) continue;
                        var cleanName = tag.Name.Trim();
                        _tagIdsByName[cleanName] = tag.Id;
                        names.Add(cleanName);
                    }

                    AvailableTags.ReplaceAll(names);
                    ValidateTagSelection();
                    TriggerCompositeValidation();
                    SaveCommand.NotifyCanExecuteChanged();
                });
            });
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

            if (IsUpdateMode)
                await Orchestrator.UpdateTagRuleAsync(ExcludeId ?? 0, normalizedKeyword, targetTagId, ct);
            else
                await Orchestrator.AddTagRuleAsync(normalizedKeyword, targetTagId, ct);
        }

        public override void Dispose()
        {
            _tagSearchDebounce.Dispose();
            base.Dispose();
        }
    }
}