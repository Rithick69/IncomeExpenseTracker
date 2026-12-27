using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Messaging;
using IncomeExpenditureTracker.Services.Orchestration;
using IncomeExpenditureTracker.UI.Shared;

namespace IncomeExpenditureTracker.UI.MasterData
{
    /// <summary>
    /// Identifies each of the 10 Master Data & Taxonomy workspace tabs.
    /// Used for lazy loading, dirty-tab tracking, and per-tab cancellation ownership.
    /// </summary>
    public enum TaxonomyTab
    {
        Payees = 0,
        Tags = 1,
        Categories = 2,
        SubCategories = 3,
        Accounts = 4,
        Entities = 5,
        TagRules = 6,
        Synonyms = 7,
        ImportBatches = 8,
        UserSettings = 9
    }

    /// <summary>
    /// Architectural highlights:
    /// 1. Lazy Tab Loading: Only loads the active tab on startup (1 query instead of 10).
    ///    Other tabs load on first visit or when marked dirty by a domain broker event.
    /// 2. Two-Tier Scaling:
    ///    • Tier 1 (Small tables: Categories, SubCategories, Tags, Accounts, Entities, Settings)
    ///      use plain List&lt;T&gt; backing stores + debounced in-memory filtering + RangeObservableCollection.
    ///    • Tier 2 (Unbounded tables: Payees, TagRules, Synonyms, ImportBatches)
    ///      use SQLite LIMIT/OFFSET pagination via MasterDataOrchestrator + debounced server-side search.
    /// 3. Per-Tab Latest-Request Concurrency: Overlapping refreshes cancel older tokens and discard
    ///    stale responses using atomic version counters.
    /// 4. Idempotent Mutations & Loading Model: Uses ShowLoadingOverlayMessage/HideLoadingOverlayMessage
    ///    for blocking mutations (Delete/Revert) with a strict re-entrancy lock, plus a non-blocking
    ///    IsLoading progress bar for fast tab/page switches.
    /// </summary>
    public partial class DataTaxonomyViewModel : ViewModelBase
    {
        // =========================================================================
        // 1. DEPENDENCIES, LIFECYCLE & CONCURRENCY STATE
        // =========================================================================

        private readonly IMasterDataOrchestrator _orchestrator;
        private readonly ITransactionReviewOrchestrator _transactionOrchestrator;
        private readonly IApplicationBroker _broker;
        private readonly ILogger<DataTaxonomyViewModel> _logger;

        // Master cancellation token for the entire view lifecycle (cancelled in Dispose).
        private readonly CancellationTokenSource _viewCts = new();
        private readonly CancellationToken _viewToken;

        // Per-tab concurrency control: each tab owns its own CTS and monotonically increasing request ID
        // so switching tabs or typing rapidly never lets an older DB response overwrite a newer one.
        private readonly ConcurrentDictionary<TaxonomyTab, CancellationTokenSource> _tabCts = new();
        private readonly ConcurrentDictionary<TaxonomyTab, long> _tabRequestVersions = new();

        // Lazy-loading & staleness tracking:
        // _loadedTabs tracks tabs hydrated at least once; _dirtyTabs tracks tabs invalidated by mutations.
        private readonly ConcurrentDictionary<TaxonomyTab, byte> _loadedTabs = new();
        private readonly ConcurrentDictionary<TaxonomyTab, byte> _dirtyTabs = new();

        // Separate debounce dispatchers:
        // 150ms for instant in-memory Tier-1 searches; 300ms for SQLite Tier-2 paginated queries.
        private readonly DebounceDispatcher _inMemorySearchDebounce = new(150);
        private readonly DebounceDispatcher _serverSearchDebounce = new(300);

        private bool _isInitialized;
        private bool _isDisposed;
        private bool _isOverlayActive;
        private bool _suppressFilterCallbacks;

        // Tracks active background tab fetches so the top progress bar stays visible until all finish.
        private int _activeLoadCount;

        // Idempotency lock: prevents double-clicking Delete/Revert from opening duplicate dialogs or DB calls.
        private bool _isMutating;

        [ObservableProperty] private bool _isLoading;

        // =========================================================================
        // 2. ACTIVE TAB NAVIGATION & MENU SEARCH
        // =========================================================================

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(IsPayeesSelected))]
        [NotifyPropertyChangedFor(nameof(IsTagsSelected))]
        [NotifyPropertyChangedFor(nameof(IsCategoriesSelected))]
        [NotifyPropertyChangedFor(nameof(IsSubCategoriesSelected))]
        [NotifyPropertyChangedFor(nameof(IsAccountsSelected))]
        [NotifyPropertyChangedFor(nameof(IsEntitiesSelected))]
        [NotifyPropertyChangedFor(nameof(IsTagRulesSelected))]
        [NotifyPropertyChangedFor(nameof(IsSynonymsSelected))]
        [NotifyPropertyChangedFor(nameof(IsImportBatchesSelected))]
        [NotifyPropertyChangedFor(nameof(IsUserSettingsSelected))]
        private TaxonomyTab _selectedTab = TaxonomyTab.Payees;

        public bool IsPayeesSelected => SelectedTab == TaxonomyTab.Payees;
        public bool IsTagsSelected => SelectedTab == TaxonomyTab.Tags;
        public bool IsCategoriesSelected => SelectedTab == TaxonomyTab.Categories;
        public bool IsSubCategoriesSelected => SelectedTab == TaxonomyTab.SubCategories;
        public bool IsAccountsSelected => SelectedTab == TaxonomyTab.Accounts;
        public bool IsEntitiesSelected => SelectedTab == TaxonomyTab.Entities;
        public bool IsTagRulesSelected => SelectedTab == TaxonomyTab.TagRules;
        public bool IsSynonymsSelected => SelectedTab == TaxonomyTab.Synonyms;
        public bool IsImportBatchesSelected => SelectedTab == TaxonomyTab.ImportBatches;
        public bool IsUserSettingsSelected => SelectedTab == TaxonomyTab.UserSettings;

        partial void OnSelectedTabChanged(TaxonomyTab value)
        {
            if (!_isInitialized || _isDisposed) return;
            _ = EnsureTabLoadedAsync(value);
        }

        [RelayCommand]
        public void SelectTab(TaxonomyTab tab)
        {
            SelectedTab = tab;
        }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasMenuSearchText))]
        private string _menuSearchText = string.Empty;

        public bool HasMenuSearchText => !string.IsNullOrWhiteSpace(MenuSearchText);

        [ObservableProperty] private bool _isPayeesTabVisible = true;
        [ObservableProperty] private bool _isTagsTabVisible = true;
        [ObservableProperty] private bool _isCategoriesTabVisible = true;
        [ObservableProperty] private bool _isSubCategoriesTabVisible = true;
        [ObservableProperty] private bool _isAccountsTabVisible = true;
        [ObservableProperty] private bool _isEntitiesTabVisible = true;
        [ObservableProperty] private bool _isTagRulesTabVisible = true;
        [ObservableProperty] private bool _isSynonymsTabVisible = true;
        [ObservableProperty] private bool _isImportBatchesTabVisible = true;
        [ObservableProperty] private bool _isUserSettingsTabVisible = true;

        // Section header visibility hides empty groups when filtering the left navigation panel.
        public bool IsTaxonomyGroupVisible => IsPayeesTabVisible || IsTagsTabVisible || IsCategoriesTabVisible || IsSubCategoriesTabVisible;
        public bool IsAccountsGroupVisible => IsAccountsTabVisible || IsEntitiesTabVisible;
        public bool IsAutomationGroupVisible => IsTagRulesTabVisible || IsSynonymsTabVisible;
        public bool IsSystemGroupVisible => IsImportBatchesTabVisible || IsUserSettingsTabVisible;

        partial void OnMenuSearchTextChanged(string value) => ApplyMenuFilter(value);

        [RelayCommand]
        public void ClearMenuSearch() => MenuSearchText = string.Empty;

        private void ApplyMenuFilter(string query)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                IsPayeesTabVisible = IsTagsTabVisible = IsCategoriesTabVisible = IsSubCategoriesTabVisible =
                IsAccountsTabVisible = IsEntitiesTabVisible = IsTagRulesTabVisible = IsSynonymsTabVisible =
                IsImportBatchesTabVisible = IsUserSettingsTabVisible = true;
            }
            else
            {
                var q = query.Trim().ToLowerInvariant();
                IsPayeesTabVisible = "payees".Contains(q);
                IsTagsTabVisible = "tags".Contains(q);
                IsCategoriesTabVisible = "categories".Contains(q);
                IsSubCategoriesTabVisible = "subcategories".Contains(q) || "sub-categories".Contains(q);
                IsAccountsTabVisible = "accounts".Contains(q);
                IsEntitiesTabVisible = "entities".Contains(q) || "merchants".Contains(q) || "institutions".Contains(q);
                IsTagRulesTabVisible = "tag rules".Contains(q) || "rules".Contains(q);
                IsSynonymsTabVisible = "synonyms".Contains(q) || "headers".Contains(q);
                IsImportBatchesTabVisible = "audit logs".Contains(q) || "batches".Contains(q) || "imports".Contains(q) || "import logs".Contains(q);
                IsUserSettingsTabVisible = "settings".Contains(q) || "preferences".Contains(q);
            }

            OnPropertyChanged(nameof(IsTaxonomyGroupVisible));
            OnPropertyChanged(nameof(IsAccountsGroupVisible));
            OnPropertyChanged(nameof(IsAutomationGroupVisible));
            OnPropertyChanged(nameof(IsSystemGroupVisible));
        }

        // =========================================================================
        // 3. TIER-2 PAGINATION STATE (Payees, TagRules, Synonyms, ImportBatches)
        // =========================================================================

        public PaginationState PayeesPagination { get; }
        public PaginationState TagRulesPagination { get; }
        public PaginationState SynonymsPagination { get; }
        public PaginationState ImportBatchesPagination { get; }
        public PaginationState TagsPagination { get; }

        // =========================================================================
        // 4. FILTER & SEARCH STATE (Debounced)
        // =========================================================================


        // --- MULTI-SELECT FILTER UI STATE (Badges, Clear-All Visibility, Empty States) ---
        public bool HasAvailableTagCategories => AvailableTagCategories.Count > 0;
        public bool HasSelectedTagCategories => AvailableTagCategories.Any(f => f.IsSelected);
        public string TagCategoriesButtonText => FormatFilterLabel("Category", AvailableTagCategories);

        public bool HasAvailableTagSubCategories => AvailableTagSubCategories.Count > 0;
        public bool HasSelectedTagSubCategories => AvailableTagSubCategories.Any(f => f.IsSelected);
        public string TagSubCategoriesButtonText => FormatFilterLabel("Sub-Category", AvailableTagSubCategories);

        public bool HasAvailableSubCatgCategories => AvailableSubCatgCategory.Count > 0;
        public bool HasSelectedSubCatgCategories => AvailableSubCatgCategory.Any(f => f.IsSelected);
        public string SubCatgCategoriesButtonText => FormatFilterLabel("Category", AvailableSubCatgCategory);

        public bool HasAvailableTagRuleTags => AvailableTagRuleTags.Count > 0;
        public bool HasSelectedTagRuleTags => AvailableTagRuleTags.Any(f => f.IsSelected);
        public string TagRuleTagsButtonText => FormatFilterLabel("Target Tag", AvailableTagRuleTags);

        public bool HasAvailableSynonymFields => AvailableSynonymField.Count > 0;
        public bool HasSelectedSynonymFields => AvailableSynonymField.Any(f => f.IsSelected);
        public string SynonymFieldsButtonText => FormatFilterLabel("Field Type", AvailableSynonymField);

        private static string FormatFilterLabel(string baseLabel, IEnumerable<SelectableFilter> items)
        {
            int count = items.Count(f => f.IsSelected);
            return count > 0 ? $"{baseLabel} ({count})" : baseLabel;
        }

        private void NotifyTagFilterStateChanged()
        {
            OnPropertyChanged(nameof(HasAvailableTagCategories));
            OnPropertyChanged(nameof(HasSelectedTagCategories));
            OnPropertyChanged(nameof(TagCategoriesButtonText));
            OnPropertyChanged(nameof(HasAvailableTagSubCategories));
            OnPropertyChanged(nameof(HasSelectedTagSubCategories));
            OnPropertyChanged(nameof(TagSubCategoriesButtonText));
        }

        private void NotifySubCatgFilterStateChanged()
        {
            OnPropertyChanged(nameof(HasAvailableSubCatgCategories));
            OnPropertyChanged(nameof(HasSelectedSubCatgCategories));
            OnPropertyChanged(nameof(SubCatgCategoriesButtonText));
        }

        private void NotifyTagRuleFilterStateChanged()
        {
            OnPropertyChanged(nameof(HasAvailableTagRuleTags));
            OnPropertyChanged(nameof(HasSelectedTagRuleTags));
            OnPropertyChanged(nameof(TagRuleTagsButtonText));
        }

        private void NotifySynonymFilterStateChanged()
        {
            OnPropertyChanged(nameof(HasAvailableSynonymFields));
            OnPropertyChanged(nameof(HasSelectedSynonymFields));
            OnPropertyChanged(nameof(SynonymFieldsButtonText));
        }

        // --- PAYEES (Tier 2: Server-Side) ---
        [ObservableProperty] private string? _selectedPayeeFilter = "All";
        public ObservableCollection<string> PayeeFilterOptions { get; } = new() { "All", "With Mappings", "Unmapped" };
        partial void OnSelectedPayeeFilterChanged(string? value)
        {
            if (_suppressFilterCallbacks || !_isInitialized) return;
            PayeesPagination.ResetToFirstPage();
            _ = LoadPayeesPageAsync();
        }

        // --- TAGS (Tier 1: In-Memory) ---
        [ObservableProperty] private string? _selectedTagFilter = "All";
        public ObservableCollection<string> TagFilterOptions { get; } = new() { "All", "Categorized", "Uncategorized (Misc)" };
        partial void OnSelectedTagFilterChanged(string? value)
        {
            if (_suppressFilterCallbacks || !_isInitialized) return;
            TagsPagination.ResetToFirstPage();
            _ = LoadTagsPageAsync(refreshMetadata: false);
        }

        public RangeObservableCollection<SelectableFilter> AvailableTagCategories { get; } = new();
        public RangeObservableCollection<SelectableFilter> AvailableTagSubCategories { get; } = new();

        // --- SUBCATEGORIES (Tier 1: In-Memory) ---
        public RangeObservableCollection<SelectableFilter> AvailableSubCatgCategory { get; } = new();

        // --- ACCOUNTS (Tier 1: In-Memory, Masked AccountDisplayDto) ---
        [ObservableProperty] private string? _selectedAccountFilter = "All";
        public ObservableCollection<string> AccountFilterOptions { get; } = new() { "All", "Bank Accounts (Cash/Checking)", "Credit Lines (Cards/Loans)" };
        partial void OnSelectedAccountFilterChanged(string? value) { if (!_suppressFilterCallbacks) FilterAccounts(); }

        [ObservableProperty] private string? _selectedAccountEntityFilter = "All";
        public RangeObservableCollection<string> AvailableAccountEntities { get; } = new();
        partial void OnSelectedAccountEntityFilterChanged(string? value) { if (!_suppressFilterCallbacks) FilterAccounts(); }

        // --- TAG RULES (Tier 2: Server-Side) ---
        [ObservableProperty] private string? _selectedTagRuleFilter = "All";
        public ObservableCollection<string> TagRuleFilterOptions { get; } = new() { "All", "High Priority", "Standard Priority" };
        partial void OnSelectedTagRuleFilterChanged(string? value)
        {
            if (_suppressFilterCallbacks || !_isInitialized) return;
            TagRulesPagination.ResetToFirstPage();
            _ = LoadTagRulesPageAsync(refreshMetadata: false);
        }

        public RangeObservableCollection<SelectableFilter> AvailableTagRuleTags { get; } = new();

        // --- SYNONYMS (Tier 2: Server-Side) ---
        [ObservableProperty] private string? _selectedSynonymCategoryFilter = "All";
        public RangeObservableCollection<string> AvailableSynonymCategory { get; } = new();
        public RangeObservableCollection<SelectableFilter> AvailableSynonymField { get; } = new();

        partial void OnSelectedSynonymCategoryFilterChanged(string? value)
        {
            if (_suppressFilterCallbacks || !_isInitialized) return;
            SynonymsPagination.ResetToFirstPage();
            _ = LoadSynonymsPageAsync(refreshMetadata: true);
        }

        // --- SEARCH INPUTS (Debounced to prevent UI/SQLite churn on every keystroke) ---
        [ObservableProperty] private string _payeeSearchText = string.Empty;
        [ObservableProperty] private string _tagSearchText = string.Empty;
        [ObservableProperty] private string _categorySearchText = string.Empty;
        [ObservableProperty] private string _subCategorySearchText = string.Empty;
        [ObservableProperty] private string _accountSearchText = string.Empty;
        [ObservableProperty] private string _entitySearchText = string.Empty;
        [ObservableProperty] private string _tagRuleSearchText = string.Empty;
        [ObservableProperty] private string _synonymSearchText = string.Empty;
        [ObservableProperty] private string _importBatchSearchText = string.Empty;
        [ObservableProperty] private string _userSettingSearchText = string.Empty;

        // Tier-2 searches debounce for 300ms before querying SQLite
        partial void OnPayeeSearchTextChanged(string value)
        {
            if (!_isInitialized) return;
            _serverSearchDebounce.DebounceAsync(_ => { PayeesPagination.ResetToFirstPage(); return LoadPayeesPageAsync(); }, LogBackgroundError);
        }

        partial void OnTagRuleSearchTextChanged(string value)
        {
            if (!_isInitialized) return;
            _serverSearchDebounce.DebounceAsync(_ => { TagRulesPagination.ResetToFirstPage(); return LoadTagRulesPageAsync(refreshMetadata: false); }, LogBackgroundError);
        }

        partial void OnSynonymSearchTextChanged(string value)
        {
            if (!_isInitialized) return;
            _serverSearchDebounce.DebounceAsync(_ => { SynonymsPagination.ResetToFirstPage(); return LoadSynonymsPageAsync(refreshMetadata: false); }, LogBackgroundError);
        }

        partial void OnImportBatchSearchTextChanged(string value)
        {
            if (!_isInitialized) return;
            _serverSearchDebounce.DebounceAsync(_ => { ImportBatchesPagination.ResetToFirstPage(); return LoadImportBatchesPageAsync(); }, LogBackgroundError);
        }

        // Tier-1 searches debounce for 150ms before running in-memory projection
        partial void OnTagSearchTextChanged(string value)
        {
            if (!_isInitialized) return;
            _serverSearchDebounce.DebounceAsync(_ =>
            {
                TagsPagination.ResetToFirstPage();
                return LoadTagsPageAsync(refreshMetadata: false);
            }, LogBackgroundError);
        }
        partial void OnCategorySearchTextChanged(string value) => _inMemorySearchDebounce.Debounce(FilterCategories);
        partial void OnSubCategorySearchTextChanged(string value) => _inMemorySearchDebounce.Debounce(FilterSubCategories);
        partial void OnAccountSearchTextChanged(string value) => _inMemorySearchDebounce.Debounce(FilterAccounts);
        partial void OnEntitySearchTextChanged(string value) => _inMemorySearchDebounce.Debounce(FilterEntities);
        partial void OnUserSettingSearchTextChanged(string value) => _inMemorySearchDebounce.Debounce(FilterUserSettings);

        // =========================================================================
        // 5. BACKING STORES (Plain List<T>) & UI COLLECTIONS (RangeObservableCollection)
        // =========================================================================

        // Tier-1 backing stores: plain List<T> avoids useless CollectionChanged overhead on un-bound lists.
        private List<Category> _categories = new();
        private List<SubCategoryHierarchyDto> _subCategories = new();
        private List<AccountDisplayDto> _accounts = new();
        private List<Entity> _entities = new();
        private List<UserSetting> _userSettings = new();

        // UI-bound grid collections: RangeObservableCollection emits a single Reset instead of N Add events.
        public RangeObservableCollection<Payee> FilteredPayees { get; } = new();
        public RangeObservableCollection<TagHierarchyDto> FilteredTags { get; } = new();
        public RangeObservableCollection<Category> FilteredCategories { get; } = new();
        public RangeObservableCollection<SubCategoryHierarchyDto> FilteredSubCategories { get; } = new();
        public RangeObservableCollection<AccountDisplayDto> FilteredAccounts { get; } = new();
        public RangeObservableCollection<Entity> FilteredEntities { get; } = new();
        public RangeObservableCollection<TagRuleHierarchyDto> FilteredTagRules { get; } = new();
        public RangeObservableCollection<SynonymsHierarchyDto> FilteredSynonyms { get; } = new();
        public RangeObservableCollection<ImportBatch> FilteredImportBatches { get; } = new();
        public RangeObservableCollection<UserSetting> FilteredUserSettings { get; } = new();

        // Live record count badges for Tier-1 headers (Tier-2 uses PaginationState.PageInfo)
        [ObservableProperty] private string _categoriesCountText = "0 records";
        [ObservableProperty] private string _subCategoriesCountText = "0 records";
        [ObservableProperty] private string _accountsCountText = "0 records";
        [ObservableProperty] private string _entitiesCountText = "0 records";
        [ObservableProperty] private string _userSettingsCountText = "0 records";

        // =========================================================================
        // 6. CONSTRUCTOR & INITIALIZATION
        // =========================================================================

        public DataTaxonomyViewModel(
            IMasterDataOrchestrator orchestrator,
            ITransactionReviewOrchestrator transactionReviewOrchestrator,
            IApplicationBroker broker,
            ILogger<DataTaxonomyViewModel>? logger = null)
            : base(broker)
        {
            _orchestrator = orchestrator ?? throw new ArgumentNullException(nameof(orchestrator));
            _transactionOrchestrator = transactionReviewOrchestrator ?? throw new ArgumentNullException(nameof(transactionReviewOrchestrator));
            _broker = broker ?? throw new ArgumentNullException(nameof(broker));
            _logger = logger ?? NullLogger<DataTaxonomyViewModel>.Instance;
            _viewToken = _viewCts.Token;

            PayeesPagination = new PaginationState(() => { if (_isInitialized) _ = LoadPayeesPageAsync(); });
            TagRulesPagination = new PaginationState(() => { if (_isInitialized) _ = LoadTagRulesPageAsync(refreshMetadata: false); });
            SynonymsPagination = new PaginationState(() => { if (_isInitialized) _ = LoadSynonymsPageAsync(refreshMetadata: false); });
            ImportBatchesPagination = new PaginationState(() => { if (_isInitialized) _ = LoadImportBatchesPageAsync(); });
            TagsPagination = new PaginationState(() => { if (_isInitialized) _ = LoadTagsPageAsync(refreshMetadata: false); });

            // Subscribe to domain mutations so only impacted tabs are marked dirty and refreshed if active.
            _broker.Register<EntitySavedMessage>(this, OnEntityChanged);
            _broker.Register<EntityUpdatedMessage>(this, OnEntityChanged);
            _broker.Register<EntityDeletedMessage>(this, OnEntityChanged);
        }

        /// <summary>
        /// Lazy Startup: Hydrates ONLY the currently selected tab under a loading overlay
        /// instead of blasting SQLite with 10 simultaneous table scans.
        /// </summary>
        [RelayCommand]
        public async Task InitializeAsync()
        {
            if (_isDisposed) return;

            _isInitialized = true;
            ShowOverlay("Loading taxonomy workspace...");
            try
            {
                await LoadTabCoreAsync(SelectedTab, refreshMetadata: true);
            }
            finally
            {
                HideOverlay();
            }
        }

        /// <summary>Manual refresh button for the currently active tab.</summary>
        [RelayCommand]
        public async Task RefreshActiveTabAsync()
        {
            if (_isDisposed) return;
            await LoadTabCoreAsync(SelectedTab, refreshMetadata: true);
        }

        // =========================================================================
        // 7. PER-TAB LAZY LOADING & CONCURRENCY ENGINE
        // =========================================================================

        private async Task EnsureTabLoadedAsync(TaxonomyTab tab)
        {
            if (_isDisposed) return;

            // Load only if never fetched before OR marked dirty by an earlier broker event.
            bool needsLoad = !_loadedTabs.ContainsKey(tab) || _dirtyTabs.ContainsKey(tab);
            if (!needsLoad) return;

            await LoadTabCoreAsync(tab, refreshMetadata: true);
        }

        private Task<bool> LoadTabCoreAsync(TaxonomyTab tab, bool refreshMetadata) => tab switch
        {
            TaxonomyTab.Payees => LoadPayeesPageAsync(),
            TaxonomyTab.Tags => LoadTagsPageAsync(refreshMetadata),
            TaxonomyTab.Categories => LoadCategoriesAsync(),
            TaxonomyTab.SubCategories => LoadSubCategoriesAsync(),
            TaxonomyTab.Accounts => LoadAccountsAsync(),
            TaxonomyTab.Entities => LoadEntitiesAsync(),
            TaxonomyTab.TagRules => LoadTagRulesPageAsync(refreshMetadata),
            TaxonomyTab.Synonyms => LoadSynonymsPageAsync(refreshMetadata),
            TaxonomyTab.ImportBatches => LoadImportBatchesPageAsync(),
            TaxonomyTab.UserSettings => LoadUserSettingsAsync(),
            _ => Task.FromResult(false)
        };

        /// <summary>
        /// Starts a latest-request-owned fetch for a specific tab.
        /// Cancels any previous in-flight request for the SAME tab without disturbing other tabs.
        /// </summary>
        private (CancellationTokenSource Cts, CancellationToken Token, long Version) BeginTabRequest(TaxonomyTab tab)
        {
            long version = _tabRequestVersions.AddOrUpdate(tab, 1, (_, v) => v + 1);
            var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_viewToken);
            var token = linkedCts.Token; // Capture value-type token before linkedCts can ever be disposed

            _tabCts.AddOrUpdate(tab, linkedCts, (_, oldCts) =>
            {
                try { oldCts.Cancel(); } catch (ObjectDisposedException) { }
                return linkedCts;
            });

            if (Interlocked.Increment(ref _activeLoadCount) == 1)
                RunOnUIThread(() => { if (!_isDisposed) IsLoading = true; });

            return (linkedCts, token, version);
        }

        private bool IsLatestTabRequest(TaxonomyTab tab, long version, CancellationToken ct) =>
            !_isDisposed &&
            !ct.IsCancellationRequested &&
            _tabRequestVersions.TryGetValue(tab, out var latest) &&
            latest == version;

        private void EndTabRequest(TaxonomyTab tab, CancellationTokenSource cts)
        {
            if (_tabCts.TryGetValue(tab, out var current) && ReferenceEquals(current, cts))
                _tabCts.TryRemove(tab, out _);

            cts.Dispose();

            if (Interlocked.Decrement(ref _activeLoadCount) <= 0)
            {
                Interlocked.Exchange(ref _activeLoadCount, 0);
                RunOnUIThread(() => { if (!_isDisposed) IsLoading = false; });
            }
        }

        // =========================================================================
        // 8. TIER-2 PAGINATED LOADERS (Server-Side SQLite LIMIT/OFFSET)
        // =========================================================================

        private async Task<bool> LoadPayeesPageAsync()
        {
            var (cts, token, version) = BeginTabRequest(TaxonomyTab.Payees);
            try
            {
                var request = new TaxonomyPageRequest
                {
                    SearchText = PayeeSearchText,
                    PrimaryFilter = SelectedPayeeFilter,
                    Limit = PayeesPagination.PageSize,
                    Offset = PayeesPagination.Offset
                };

                var page = await _orchestrator.GetPagedPayeesAsync(request, token);
                if (!IsLatestTabRequest(TaxonomyTab.Payees, version, token)) return false;

                RunOnUIThread(() =>
                {
                    if (!IsLatestTabRequest(TaxonomyTab.Payees, version, token)) return;

                    FilteredPayees.ReplaceAll(page.Items);
                    PayeesPagination.Update(page.Items.Count, page.TotalCount);
                    _loadedTabs[TaxonomyTab.Payees] = 0;
                    _dirtyTabs.TryRemove(TaxonomyTab.Payees, out _);
                    MergePayeeCommand.NotifyCanExecuteChanged();
                });
                return true;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load paged Payees.");
                return false;
            }
            finally
            {
                EndTabRequest(TaxonomyTab.Payees, cts);
            }
        }

        private async Task<bool> LoadTagRulesPageAsync(bool refreshMetadata)
        {
            var (cts, token, version) = BeginTabRequest(TaxonomyTab.TagRules);
            try
            {
                var selectedTags = AvailableTagRuleTags
                    .Where(f => f.IsSelected)
                    .Select(f => f.Name)
                    .ToList();

                var request = new TaxonomyPageRequest
                {
                    SearchText = TagRuleSearchText,
                    PrimaryFilter = SelectedTagRuleFilter,
                    SelectedFilters = selectedTags,
                    Limit = TagRulesPagination.PageSize,
                    Offset = TagRulesPagination.Offset
                };

                var pageTask = _orchestrator.GetPagedTagRulesAsync(request, token);
                Task<IReadOnlyList<string>>? tagsMetaTask = refreshMetadata
                    ? _orchestrator.GetDistinctRuleTagNamesAsync(token)
                    : null;

                if (tagsMetaTask != null)
                    await Task.WhenAll(pageTask, tagsMetaTask);
                else
                    await pageTask;

                if (!IsLatestTabRequest(TaxonomyTab.TagRules, version, token)) return false;

                var page = pageTask.Result;
                var distinctTags = tagsMetaTask?.Result;

                RunOnUIThread(() =>
                {
                    if (!IsLatestTabRequest(TaxonomyTab.TagRules, version, token)) return;

                    if (distinctTags != null)
                    {
                        var previouslyChecked = selectedTags.ToHashSet(StringComparer.OrdinalIgnoreCase);
                        var rebuilt = distinctTags.Select(name =>
                        {
                            var f = new SelectableFilter(name, OnTagRuleFilterCheckboxToggled);
                            if (previouslyChecked.Contains(name)) f.IsSelected = true;
                            return f;
                        });

                        _suppressFilterCallbacks = true;
                        try
                        {
                            AvailableTagRuleTags.ReplaceAll(rebuilt);
                            NotifyTagRuleFilterStateChanged();
                        }
                        finally { _suppressFilterCallbacks = false; }
                    }

                    FilteredTagRules.ReplaceAll(page.Items);
                    TagRulesPagination.Update(page.Items.Count, page.TotalCount);
                    _loadedTabs[TaxonomyTab.TagRules] = 0;
                    _dirtyTabs.TryRemove(TaxonomyTab.TagRules, out _);
                });

                return true;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load paged Tag Rules.");
                return false;
            }
            finally
            {
                EndTabRequest(TaxonomyTab.TagRules, cts);
            }
        }

        private async Task<bool> LoadSynonymsPageAsync(bool refreshMetadata)
        {
            var (cts, token, version) = BeginTabRequest(TaxonomyTab.Synonyms);
            try
            {
                var selectedFields = AvailableSynonymField
                    .Where(f => f.IsSelected)
                    .Select(f => f.Name)
                    .ToList();

                var categoryScope = string.IsNullOrWhiteSpace(SelectedSynonymCategoryFilter) || SelectedSynonymCategoryFilter == "All"
                    ? null
                    : SelectedSynonymCategoryFilter;

                var request = new TaxonomyPageRequest
                {
                    SearchText = SynonymSearchText,
                    PrimaryFilter = categoryScope,
                    SelectedFilters = selectedFields,
                    Limit = SynonymsPagination.PageSize,
                    Offset = SynonymsPagination.Offset
                };

                var pageTask = _orchestrator.GetPagedSynonymsAsync(request, token);
                Task<(IReadOnlyList<string> Categories, IReadOnlyList<string> FieldTypes)>? metaTask = refreshMetadata
                    ? _orchestrator.GetSynonymFilterMetadataAsync(categoryScope, token)
                    : null;

                if (metaTask != null)
                    await Task.WhenAll(pageTask, metaTask);
                else
                    await pageTask;

                if (!IsLatestTabRequest(TaxonomyTab.Synonyms, version, token)) return false;

                var page = pageTask.Result;
                (IReadOnlyList<string> Categories, IReadOnlyList<string> FieldTypes)? meta = metaTask?.Result;

                RunOnUIThread(() =>
                {
                    if (!IsLatestTabRequest(TaxonomyTab.Synonyms, version, token)) return;

                    if (meta.HasValue)
                    {
                        var previouslyChecked = selectedFields.ToHashSet(StringComparer.OrdinalIgnoreCase);

                        _suppressFilterCallbacks = true;
                        try
                        {
                            var catOptions = new List<string> { "All" };
                            catOptions.AddRange(meta.Value.Categories);
                            AvailableSynonymCategory.ReplaceAll(catOptions);
                            if (string.IsNullOrEmpty(SelectedSynonymCategoryFilter) || !catOptions.Contains(SelectedSynonymCategoryFilter))
                                SelectedSynonymCategoryFilter = "All";

                            var rebuiltFields = meta.Value.FieldTypes.Select(fName =>
                            {
                                var f = new SelectableFilter(fName, OnSynonymFieldCheckboxToggled);
                                if (previouslyChecked.Contains(fName)) f.IsSelected = true;
                                return f;
                            });
                            AvailableSynonymField.ReplaceAll(rebuiltFields);
                            NotifySynonymFilterStateChanged();
                        }
                        finally
                        {
                            _suppressFilterCallbacks = false;
                        }
                    }

                    FilteredSynonyms.ReplaceAll(page.Items);
                    SynonymsPagination.Update(page.Items.Count, page.TotalCount);
                    _loadedTabs[TaxonomyTab.Synonyms] = 0;
                    _dirtyTabs.TryRemove(TaxonomyTab.Synonyms, out _);
                });

                return true;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load paged Synonyms.");
                return false;
            }
            finally
            {
                EndTabRequest(TaxonomyTab.Synonyms, cts);
            }
        }

        private async Task<bool> LoadImportBatchesPageAsync()
        {
            var (cts, token, version) = BeginTabRequest(TaxonomyTab.ImportBatches);
            try
            {
                var request = new TaxonomyPageRequest
                {
                    SearchText = ImportBatchSearchText,
                    Limit = ImportBatchesPagination.PageSize,
                    Offset = ImportBatchesPagination.Offset
                };

                var page = await _orchestrator.GetPagedImportBatchesAsync(request, token);
                if (!IsLatestTabRequest(TaxonomyTab.ImportBatches, version, token)) return false;

                RunOnUIThread(() =>
                {
                    if (!IsLatestTabRequest(TaxonomyTab.ImportBatches, version, token)) return;

                    FilteredImportBatches.ReplaceAll(page.Items);
                    ImportBatchesPagination.Update(page.Items.Count, page.TotalCount);
                    _loadedTabs[TaxonomyTab.ImportBatches] = 0;
                    _dirtyTabs.TryRemove(TaxonomyTab.ImportBatches, out _);
                });

                return true;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load paged Import Batches.");
                return false;
            }
            finally
            {
                EndTabRequest(TaxonomyTab.ImportBatches, cts);
            }
        }

        // Tier-2 Pagination Navigation Commands (with rollback on failed fetch)
        [RelayCommand]
        public async Task NextPageAsync(TaxonomyTab tab)
        {
            var state = GetPaginationState(tab);
            if (state == null || !state.CanGoNext) return;

            int previousOffset = state.Offset;
            state.Offset += state.PageSize;

            bool succeeded = await LoadTabCoreAsync(tab, refreshMetadata: false);

            // Roll back if the page returned empty past the end of the dataset
            if (!succeeded || (state.Offset > 0 && state.Offset >= state.TotalCount))
                state.Offset = previousOffset;
        }

        [RelayCommand]
        public async Task PreviousPageAsync(TaxonomyTab tab)
        {
            var state = GetPaginationState(tab);
            if (state == null || !state.CanGoPrevious) return;

            int previousOffset = state.Offset;
            state.Offset = Math.Max(0, state.Offset - state.PageSize);

            bool succeeded = await LoadTabCoreAsync(tab, refreshMetadata: false);
            if (!succeeded)
                state.Offset = previousOffset;
        }

        private PaginationState? GetPaginationState(TaxonomyTab tab) => tab switch
        {
            TaxonomyTab.Payees => PayeesPagination,
            TaxonomyTab.Tags => TagsPagination,
            TaxonomyTab.TagRules => TagRulesPagination,
            TaxonomyTab.Synonyms => SynonymsPagination,
            TaxonomyTab.ImportBatches => ImportBatchesPagination,
            _ => null
        };

        // =========================================================================
        // 9. TIER-1 LAZY IN-MEMORY LOADERS (Small Bounded Tables)
        // =========================================================================

        private async Task<bool> LoadCategoriesAsync()
        {
            var (cts, token, version) = BeginTabRequest(TaxonomyTab.Categories);
            try
            {
                var data = await _orchestrator.GetAllCategoriesAsync(token);
                if (!IsLatestTabRequest(TaxonomyTab.Categories, version, token)) return false;

                RunOnUIThread(() =>
                {
                    if (!IsLatestTabRequest(TaxonomyTab.Categories, version, token)) return;
                    _categories = data.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
                    _loadedTabs[TaxonomyTab.Categories] = 0;
                    _dirtyTabs.TryRemove(TaxonomyTab.Categories, out _);
                    FilterCategories();
                });
                return true;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load Categories.");
                return false;
            }
            finally { EndTabRequest(TaxonomyTab.Categories, cts); }
        }

        private async Task<bool> LoadSubCategoriesAsync()
        {
            var (cts, token, version) = BeginTabRequest(TaxonomyTab.SubCategories);
            try
            {
                var data = (await _orchestrator.GetAllSubCategoriesWithHierarchyAsync(token)).ToList();
                if (!IsLatestTabRequest(TaxonomyTab.SubCategories, version, token)) return false;

                RunOnUIThread(() =>
                {
                    if (!IsLatestTabRequest(TaxonomyTab.SubCategories, version, token)) return;

                    var previouslyChecked = AvailableSubCatgCategory.Where(f => f.IsSelected).Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var distinctCats = data
                        .Where(s => !string.IsNullOrEmpty(s.CategoryName))
                        .Select(s => s.CategoryName!)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(c => c)
                        .Select(cat =>
                        {
                            var f = new SelectableFilter(cat, () =>
                            {
                                NotifySubCatgFilterStateChanged();
                                if (!_suppressFilterCallbacks) FilterSubCategories();
                            });
                            if (previouslyChecked.Contains(cat)) f.IsSelected = true;
                            return f;
                        });

                    _suppressFilterCallbacks = true;
                    try
                    {
                        AvailableSubCatgCategory.ReplaceAll(distinctCats);
                        NotifySubCatgFilterStateChanged();
                    }
                    finally { _suppressFilterCallbacks = false; }

                    _subCategories = data;
                    _loadedTabs[TaxonomyTab.SubCategories] = 0;
                    _dirtyTabs.TryRemove(TaxonomyTab.SubCategories, out _);
                    FilterSubCategories();
                });

                return true;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load SubCategories.");
                return false;
            }
            finally { EndTabRequest(TaxonomyTab.SubCategories, cts); }
        }

        private async Task<bool> LoadTagsPageAsync(bool refreshMetadata)
        {
            var (cts, token, version) = BeginTabRequest(TaxonomyTab.Tags);
            try
            {
                var selectedCats = AvailableTagCategories
                    .Where(f => f.IsSelected)
                    .Select(f => f.Name)
                    .ToList();

                var selectedSubs = AvailableTagSubCategories
                    .Where(f => f.IsSelected)
                    .Select(f => f.Name)
                    .ToList();

                (IReadOnlyList<string> Categories, IReadOnlyList<string> SubCategories)? meta = null;

                // When Categories change or the tab reloads, fetch cascading SubCategory metadata FIRST
                // so any SubCategory that no longer belongs to the selected Categories is pruned before
                // querying the page (prevents a false empty page when switching Categories).
                if (refreshMetadata)
                {
                    meta = await _orchestrator.GetTagFilterMetadataAsync(selectedCats, token);
                    if (!IsLatestTabRequest(TaxonomyTab.Tags, version, token)) return false;

                    var validSubSet = meta.Value.SubCategories.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    selectedSubs = selectedSubs.Where(validSubSet.Contains).ToList();
                }

                var request = new TaxonomyPageRequest
                {
                    SearchText = TagSearchText,
                    PrimaryFilter = SelectedTagFilter,
                    SelectedFilters = selectedCats,
                    SecondarySelectedFilters = selectedSubs,
                    Limit = TagsPagination.PageSize,
                    Offset = TagsPagination.Offset
                };

                var page = await _orchestrator.GetPagedTagsAsync(request, token);
                if (!IsLatestTabRequest(TaxonomyTab.Tags, version, token)) return false;

                RunOnUIThread(() =>
                {
                    if (!IsLatestTabRequest(TaxonomyTab.Tags, version, token)) return;

                    if (meta.HasValue)
                    {
                        var checkedCats = selectedCats.ToHashSet(StringComparer.OrdinalIgnoreCase);
                        var checkedSubs = selectedSubs.ToHashSet(StringComparer.OrdinalIgnoreCase);

                        _suppressFilterCallbacks = true;
                        try
                        {
                            AvailableTagCategories.ReplaceAll(meta.Value.Categories.Select(cat =>
                            {
                                var f = new SelectableFilter(cat, OnTagCategoryFilterToggled);
                                if (checkedCats.Contains(cat)) f.IsSelected = true;
                                return f;
                            }));

                            AvailableTagSubCategories.ReplaceAll(meta.Value.SubCategories.Select(sub =>
                            {
                                var f = new SelectableFilter(sub, OnTagSubCategoryFilterToggled);
                                if (checkedSubs.Contains(sub)) f.IsSelected = true;
                                return f;
                            }));

                            NotifyTagFilterStateChanged();
                        }
                        finally
                        {
                            _suppressFilterCallbacks = false;
                        }
                    }

                    FilteredTags.ReplaceAll(page.Items);
                    TagsPagination.Update(page.Items.Count, page.TotalCount);
                    _loadedTabs[TaxonomyTab.Tags] = 0;
                    _dirtyTabs.TryRemove(TaxonomyTab.Tags, out _);
                });

                return true;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load paged Tags.");
                return false;
            }
            finally
            {
                EndTabRequest(TaxonomyTab.Tags, cts);
            }
        }

        /// <summary>
        /// Loads Accounts strictly through masked AccountDisplayDto projections so raw
        /// account/card numbers never enter UI memory.
        /// </summary>
        private async Task<bool> LoadAccountsAsync()
        {
            var (cts, token, version) = BeginTabRequest(TaxonomyTab.Accounts);
            try
            {
                var data = (await _orchestrator.GetAccountDisplaysAsync(token)).ToList();
                if (!IsLatestTabRequest(TaxonomyTab.Accounts, version, token)) return false;

                RunOnUIThread(() =>
                {
                    if (!IsLatestTabRequest(TaxonomyTab.Accounts, version, token)) return;

                    var entityOptions = new List<string> { "All" };
                    entityOptions.AddRange(data
                        .Where(a => !string.IsNullOrWhiteSpace(a.InstitutionName))
                        .Select(a => a.InstitutionName)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(e => e));

                    _suppressFilterCallbacks = true;
                    try
                    {
                        AvailableAccountEntities.ReplaceAll(entityOptions);
                        if (string.IsNullOrEmpty(SelectedAccountEntityFilter) || !entityOptions.Contains(SelectedAccountEntityFilter))
                            SelectedAccountEntityFilter = "All";
                    }
                    finally { _suppressFilterCallbacks = false; }

                    _accounts = data;
                    _loadedTabs[TaxonomyTab.Accounts] = 0;
                    _dirtyTabs.TryRemove(TaxonomyTab.Accounts, out _);
                    FilterAccounts();
                });
                return true;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load masked Accounts.");
                return false;
            }
            finally { EndTabRequest(TaxonomyTab.Accounts, cts); }
        }

        private async Task<bool> LoadEntitiesAsync()
        {
            var (cts, token, version) = BeginTabRequest(TaxonomyTab.Entities);
            try
            {
                var data = await _orchestrator.GetAllEntitiesAsync(token);
                if (!IsLatestTabRequest(TaxonomyTab.Entities, version, token)) return false;

                RunOnUIThread(() =>
                {
                    if (!IsLatestTabRequest(TaxonomyTab.Entities, version, token)) return;
                    _entities = data.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
                    _loadedTabs[TaxonomyTab.Entities] = 0;
                    _dirtyTabs.TryRemove(TaxonomyTab.Entities, out _);
                    FilterEntities();
                    MergeEntityCommand.NotifyCanExecuteChanged();
                });
                return true;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load Entities.");
                return false;
            }
            finally { EndTabRequest(TaxonomyTab.Entities, cts); }
        }

        private async Task<bool> LoadUserSettingsAsync()
        {
            var (cts, token, version) = BeginTabRequest(TaxonomyTab.UserSettings);
            try
            {
                var data = await _orchestrator.GetAllSettingsAsync(token);
                if (!IsLatestTabRequest(TaxonomyTab.UserSettings, version, token)) return false;

                RunOnUIThread(() =>
                {
                    if (!IsLatestTabRequest(TaxonomyTab.UserSettings, version, token)) return;
                    _userSettings = data.OrderBy(s => s.SettingKey, StringComparer.OrdinalIgnoreCase).ToList();
                    _loadedTabs[TaxonomyTab.UserSettings] = 0;
                    _dirtyTabs.TryRemove(TaxonomyTab.UserSettings, out _);
                    FilterUserSettings();
                });
                return true;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to load User Settings.");
                return false;
            }
            finally { EndTabRequest(TaxonomyTab.UserSettings, cts); }
        }

        // =========================================================================
        // 10. FILTER CALLBACKS, CLEAR COMMANDS & TIER-1 PROJECTIONS
        // =========================================================================

        private void OnTagRuleFilterCheckboxToggled()
        {
            if (_suppressFilterCallbacks || !_isInitialized) return;
            _serverSearchDebounce.DebounceAsync(_ =>
            {
                TagRulesPagination.ResetToFirstPage();
                return LoadTagRulesPageAsync(refreshMetadata: false);
            }, LogBackgroundError);
            NotifyTagRuleFilterStateChanged();
        }

        private void OnSynonymFieldCheckboxToggled()
        {
            if (_suppressFilterCallbacks || !_isInitialized) return;
            _serverSearchDebounce.DebounceAsync(_ =>
            {
                SynonymsPagination.ResetToFirstPage();
                return LoadSynonymsPageAsync(refreshMetadata: false);
            }, LogBackgroundError);
            NotifySynonymFilterStateChanged();
        }

        [RelayCommand]
        public void ClearCategoryFilters()
        {
            _suppressFilterCallbacks = true;
            try { foreach (var f in AvailableTagCategories) f.IsSelected = false; }
            finally { _suppressFilterCallbacks = false; }

            TagsPagination.ResetToFirstPage();
            _ = LoadTagsPageAsync(refreshMetadata: true);
            NotifyTagFilterStateChanged();
        }

        [RelayCommand]
        public void ClearSubCategoryFilters()
        {
            _suppressFilterCallbacks = true;
            try { foreach (var f in AvailableTagSubCategories) f.IsSelected = false; }
            finally { _suppressFilterCallbacks = false; }

            TagsPagination.ResetToFirstPage();
            _ = LoadTagsPageAsync(refreshMetadata: false);
            NotifyTagFilterStateChanged();
        }

        [RelayCommand]
        public void ClearSubCatgFilters()
        {
            _suppressFilterCallbacks = true;
            try { foreach (var f in AvailableSubCatgCategory) f.IsSelected = false; }
            finally { _suppressFilterCallbacks = false; }
            NotifySubCatgFilterStateChanged();
            FilterSubCategories();
        }

        [RelayCommand]
        public void ClearTagFilters()
        {
            _suppressFilterCallbacks = true;
            try { foreach (var f in AvailableTagRuleTags) f.IsSelected = false; }
            finally { _suppressFilterCallbacks = false; }

            TagRulesPagination.ResetToFirstPage();
            _ = LoadTagRulesPageAsync(refreshMetadata: false);
            NotifyTagRuleFilterStateChanged();
        }

        [RelayCommand]
        public void ClearFieldTypeFilters()
        {
            _suppressFilterCallbacks = true;
            try { foreach (var f in AvailableSynonymField) f.IsSelected = false; }
            finally { _suppressFilterCallbacks = false; }

            SynonymsPagination.ResetToFirstPage();
            _ = LoadSynonymsPageAsync(refreshMetadata: false);
            NotifySynonymFilterStateChanged();
        }

        [RelayCommand]
        public void ClearTabSearch(TaxonomyTab tab)
        {
            switch (tab)
            {
                case TaxonomyTab.Payees: PayeeSearchText = string.Empty; break;
                case TaxonomyTab.Tags: TagSearchText = string.Empty; break;
                case TaxonomyTab.Categories: CategorySearchText = string.Empty; break;
                case TaxonomyTab.SubCategories: SubCategorySearchText = string.Empty; break;
                case TaxonomyTab.Accounts: AccountSearchText = string.Empty; break;
                case TaxonomyTab.Entities: EntitySearchText = string.Empty; break;
                case TaxonomyTab.TagRules: TagRuleSearchText = string.Empty; break;
                case TaxonomyTab.Synonyms: SynonymSearchText = string.Empty; break;
                case TaxonomyTab.ImportBatches: ImportBatchSearchText = string.Empty; break;
                case TaxonomyTab.UserSettings: UserSettingSearchText = string.Empty; break;
            }
        }

        private void FilterCategories()
        {
            RunOnUIThread(() =>
            {
                var search = CategorySearchText?.Trim() ?? string.Empty;
                var results = string.IsNullOrEmpty(search)
                    ? _categories
                    : _categories.Where(c => c.Name != null && c.Name.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();

                FilteredCategories.ReplaceAll(results);
                CategoriesCountText = FormatCount(results.Count, _categories.Count);
            });
        }

        private void FilterSubCategories()
        {
            RunOnUIThread(() =>
            {
                var search = SubCategorySearchText?.Trim() ?? string.Empty;
                IEnumerable<SubCategoryHierarchyDto> query = _subCategories;

                if (!string.IsNullOrEmpty(search))
                {
                    query = query.Where(s =>
                        (s.SubCategoryName != null && s.SubCategoryName.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
                        (s.CategoryName != null && s.CategoryName.Contains(search, StringComparison.OrdinalIgnoreCase)));
                }

                var selectedCats = AvailableSubCatgCategory.Where(f => f.IsSelected).Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (selectedCats.Count > 0)
                    query = query.Where(s => s.CategoryName != null && selectedCats.Contains(s.CategoryName));

                var results = query.ToList();
                FilteredSubCategories.ReplaceAll(results);
                SubCategoriesCountText = FormatCount(results.Count, _subCategories.Count);
            });
        }

        private void FilterAccounts()
        {
            RunOnUIThread(() =>
            {
                IEnumerable<AccountDisplayDto> query = _accounts;

                if (!string.IsNullOrWhiteSpace(AccountSearchText))
                {
                    var search = AccountSearchText.Trim();
                    query = query.Where(a =>
                        a.DisplayName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                        a.MaskedNumber.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                        a.InstitutionName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                        (a.AccountType != null && a.AccountType.Contains(search, StringComparison.OrdinalIgnoreCase)));
                }

                if (!string.IsNullOrEmpty(SelectedAccountFilter) && SelectedAccountFilter != "All")
                {
                    if (SelectedAccountFilter == "Credit Lines (Cards/Loans)")
                    {
                        query = query.Where(a =>
                            a.HasCardNumber ||
                            (a.AccountType != null && (a.AccountType.Contains("Credit", StringComparison.OrdinalIgnoreCase) || a.AccountType.Contains("Loan", StringComparison.OrdinalIgnoreCase))) ||
                            (decimal.TryParse(a.CreditLimit, out var limit) && limit > 0));
                    }
                    else if (SelectedAccountFilter == "Bank Accounts (Cash/Checking)")
                    {
                        query = query.Where(a =>
                            a.AccountType != null && (
                                a.AccountType.Contains("Checking", StringComparison.OrdinalIgnoreCase) ||
                                a.AccountType.Contains("Savings", StringComparison.OrdinalIgnoreCase) ||
                                a.AccountType.Contains("Cash", StringComparison.OrdinalIgnoreCase)));
                    }
                }

                if (!string.IsNullOrEmpty(SelectedAccountEntityFilter) && SelectedAccountEntityFilter != "All")
                    query = query.Where(a => string.Equals(a.InstitutionName, SelectedAccountEntityFilter, StringComparison.OrdinalIgnoreCase));

                var results = query.ToList();
                FilteredAccounts.ReplaceAll(results);
                AccountsCountText = FormatCount(results.Count, _accounts.Count);
            });
        }

        private void FilterEntities()
        {
            RunOnUIThread(() =>
            {
                var search = EntitySearchText?.Trim() ?? string.Empty;
                var results = string.IsNullOrEmpty(search)
                    ? _entities
                    : _entities.Where(e =>
                        (e.Name != null && e.Name.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
                        (e.Country != null && e.Country.Contains(search, StringComparison.OrdinalIgnoreCase))).ToList();

                FilteredEntities.ReplaceAll(results);
                EntitiesCountText = FormatCount(results.Count, _entities.Count);
            });
        }

        private void FilterUserSettings()
        {
            RunOnUIThread(() =>
            {
                var search = UserSettingSearchText?.Trim() ?? string.Empty;
                var results = string.IsNullOrEmpty(search)
                    ? _userSettings
                    : _userSettings.Where(u =>
                        (u.SettingKey != null && u.SettingKey.Contains(search, StringComparison.OrdinalIgnoreCase)) ||
                        (u.SettingValue != null && u.SettingValue.Contains(search, StringComparison.OrdinalIgnoreCase))).ToList();

                FilteredUserSettings.ReplaceAll(results);
                UserSettingsCountText = FormatCount(results.Count, _userSettings.Count);
            });
        }

        private void OnTagCategoryFilterToggled()
        {
            if (_suppressFilterCallbacks || !_isInitialized) return;
            _serverSearchDebounce.DebounceAsync(_ =>
            {
                TagsPagination.ResetToFirstPage();
                return LoadTagsPageAsync(refreshMetadata: true);
            }, LogBackgroundError);
            NotifyTagFilterStateChanged();
        }

        private void OnTagSubCategoryFilterToggled()
        {
            if (_suppressFilterCallbacks || !_isInitialized) return;
            _serverSearchDebounce.DebounceAsync(_ =>
            {
                TagsPagination.ResetToFirstPage();
                return LoadTagsPageAsync(refreshMetadata: false);
            }, LogBackgroundError);
            NotifyTagFilterStateChanged();
        }

        private static string FormatCount(int filtered, int total) =>
            filtered == total ? $"{total:N0} records" : $"{filtered:N0} of {total:N0} records";

        // =========================================================================
        // 11. ROW-LEVEL CRUD COMMANDS (Idempotent + Overlay Protected)
        // =========================================================================

        /// <summary>
        /// Standardized idempotent wrapper for destructive commands (Delete / Revert).
        /// Prevents double-click races, shows confirmation, locks UI with loading overlay,
        /// and surfaces business hard-blocks as friendly Warning toasts.
        /// </summary>
        private async Task ExecuteConfirmedMutationAsync(
            string dialogTitle,
            string dialogMessage,
            string overlayMessage,
            Func<CancellationToken, Task> mutationAsync,
            TaxonomyTab? forceRefreshTab = null)
        {
            if (_isMutating || _isDisposed) return;

            _isMutating = true;
            try
            {
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _broker.Send(new ShowConfirmationMessage(dialogTitle, dialogMessage, tcs));

                if (!await tcs.Task || _isDisposed) return;

                ShowOverlay(overlayMessage);
                try
                {
                    await mutationAsync(_viewToken);

                    // Used only for operations that don't emit EntityDeletedMessage (e.g., RevertImportBatchAsync)
                    if (forceRefreshTab.HasValue)
                    {
                        _dirtyTabs[forceRefreshTab.Value] = 0;
                        if (SelectedTab == forceRefreshTab.Value)
                            await LoadTabCoreAsync(forceRefreshTab.Value, refreshMetadata: true);
                    }
                }
                catch (OperationCanceledException) { }
                catch (InvalidOperationException ex)
                {
                    // Business Hard Blocks (e.g., Payee/Account linked to historical transactions)
                    _broker.Send(new ToastNotificationMessage(ex.Message, NotificationType.Warning));
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Mutation failed during '{Title}'.", dialogTitle);
                }
                finally
                {
                    HideOverlay();
                }
            }
            finally
            {
                _isMutating = false;
            }
        }

        // --- PAYEES ---
        [RelayCommand] public void OpenCreatePayee() => _broker.Send(new ShowEntityFormModalMessage(DomainEntity.Payee, FormMode.Create));
        [RelayCommand] public void UpdatePayee(Payee? payee) { if (payee != null) _broker.Send(new ShowEntityFormModalMessage(DomainEntity.Payee, FormMode.Update, payee.Id)); }
        private bool CanMergePayee(Payee? payee) => PayeesPagination.TotalCount > 1;
        [RelayCommand(CanExecute = nameof(CanMergePayee))] public void MergePayee(Payee? payee) { if (payee != null) _broker.Send(new ShowEntityMergeModalMessage(DomainEntity.Payee, payee.Id, payee.Name)); }
        [RelayCommand]
        public Task DeletePayeeAsync(Payee? payee) => payee == null ? Task.CompletedTask : ExecuteConfirmedMutationAsync(
            "Delete Payee",
            $"Are you sure you want to delete '{payee.Name}'? If historical transactions are linked, this will be strictly blocked to protect AIS tax records.",
            "Deleting payee...",
            ct => _orchestrator.DeletePayeeAsync(payee.Id, ct));

        // --- TAGS ---
        [RelayCommand] public void OpenCreateTag() => _broker.Send(new ShowEntityFormModalMessage(DomainEntity.Tag, FormMode.Create));
        [RelayCommand] public void UpdateTag(TagHierarchyDto? tag) { if (tag != null) _broker.Send(new ShowEntityFormModalMessage(DomainEntity.Tag, FormMode.Update, tag.TagId)); }
        [RelayCommand]
        public Task DeleteTagAsync(TagHierarchyDto? tag) => tag == null ? Task.CompletedTask : ExecuteConfirmedMutationAsync(
            "Safe Re-Parenting Warning",
            $"Deleting tag '{tag.TagName}' will safely re-parent all historical transactions to the system 'Misc Tag'. Associated tag rules will be removed. Proceed?",
            "Deleting tag...",
            ct => _orchestrator.DeleteTagSafeAsync(tag.TagId, ct));

        // --- CATEGORIES ---
        [RelayCommand] public void OpenCreateCategory() => _broker.Send(new ShowEntityFormModalMessage(DomainEntity.Category, FormMode.Create));
        [RelayCommand] public void UpdateCategory(Category? category) { if (category != null) _broker.Send(new ShowEntityFormModalMessage(DomainEntity.Category, FormMode.Update, category.Id)); }
        [RelayCommand]
        public Task DeleteCategoryAsync(Category? category) => category == null ? Task.CompletedTask : ExecuteConfirmedMutationAsync(
            "Safe Re-Parenting Warning",
            $"Deleting category '{category.Name}' will decouple child subcategories without deleting them. Proceed?",
            "Deleting category...",
            ct => _orchestrator.DeleteCategorySafeAsync(category.Id, ct));

        // --- SUBCATEGORIES ---
        [RelayCommand] public void OpenCreateSubCategory() => _broker.Send(new ShowEntityFormModalMessage(DomainEntity.SubCategory, FormMode.Create));
        [RelayCommand] public void UpdateSubCategory(SubCategoryHierarchyDto? sub) { if (sub != null) _broker.Send(new ShowEntityFormModalMessage(DomainEntity.SubCategory, FormMode.Update, sub.SubCategoryId)); }
        [RelayCommand]
        public Task DeleteSubCategoryAsync(SubCategoryHierarchyDto? sub) => sub == null ? Task.CompletedTask : ExecuteConfirmedMutationAsync(
            "Safe Re-Parenting Warning",
            $"Deleting '{sub.SubCategoryName}' will unlink it from tags. Proceed?",
            "Deleting sub-category...",
            ct => _orchestrator.DeleteSubCategorySafeAsync(sub.SubCategoryId, ct));

        // --- ACCOUNTS (Masked AccountDisplayDto) ---
        [RelayCommand] public void OpenCreateAccount() => _broker.Send(new ShowEntityFormModalMessage(DomainEntity.Account, FormMode.Create));
        [RelayCommand] public void UpdateAccount(AccountDisplayDto? account) { if (account != null) _broker.Send(new ShowEntityFormModalMessage(DomainEntity.Account, FormMode.Update, account.Id)); }
        [RelayCommand]
        public Task DeleteAccountAsync(AccountDisplayDto? account) => account == null ? Task.CompletedTask : ExecuteConfirmedMutationAsync(
            "Delete Account",
            $"Are you sure you want to delete '{account.DisplayName}'?",
            "Deleting account...",
            ct => _orchestrator.DeleteAccountAsync(account.Id, ct));

        // --- ENTITIES (Institutions) ---
        [RelayCommand] public void OpenCreateEntity() => _broker.Send(new ShowEntityFormModalMessage(DomainEntity.Entity, FormMode.Create));
        [RelayCommand] public void UpdateEntity(Entity? entity) { if (entity != null) _broker.Send(new ShowEntityFormModalMessage(DomainEntity.Entity, FormMode.Update, entity.Id)); }
        private bool CanMergeEntity(Entity? entity) => _entities.Count > 1;
        [RelayCommand(CanExecute = nameof(CanMergeEntity))] public void MergeEntity(Entity? entity) { if (entity != null) _broker.Send(new ShowEntityMergeModalMessage(DomainEntity.Entity, entity.Id, entity.Name)); }
        [RelayCommand]
        public Task DeleteEntityAsync(Entity? entity) => entity == null ? Task.CompletedTask : ExecuteConfirmedMutationAsync(
            "Delete Institution",
            $"Are you sure you want to delete '{entity.Name}'?",
            "Deleting institution...",
            ct => _orchestrator.DeleteEntityAsync(entity.Id, ct));

        // --- TAG RULES ---
        [RelayCommand] public void OpenCreateTagRule() => _broker.Send(new ShowEntityFormModalMessage(DomainEntity.TagRule, FormMode.Create));
        [RelayCommand] public void UpdateTagRule(TagRuleHierarchyDto? rule) { if (rule != null) _broker.Send(new ShowEntityFormModalMessage(DomainEntity.TagRule, FormMode.Update, rule.TagRuleId)); }
        [RelayCommand]
        public Task DeleteTagRuleAsync(TagRuleHierarchyDto? rule) => rule == null ? Task.CompletedTask : ExecuteConfirmedMutationAsync(
            "Delete Rule",
            $"Delete rule for keyword '{rule.Keyword}'?",
            "Deleting tag rule...",
            ct => _orchestrator.DeleteTagRuleAsync(rule.TagRuleId, ct));

        // --- SYNONYMS ---
        [RelayCommand] public void OpenCreateSynonym() => _broker.Send(new ShowEntityFormModalMessage(DomainEntity.Synonym, FormMode.Create));
        [RelayCommand] public void UpdateSynonym(SynonymsHierarchyDto? synonym) { if (synonym != null) _broker.Send(new ShowEntityFormModalMessage(DomainEntity.Synonym, FormMode.Update, synonym.SynonymsId)); }
        [RelayCommand]
        public Task DeleteSynonymAsync(SynonymsHierarchyDto? synonym) => synonym == null ? Task.CompletedTask : ExecuteConfirmedMutationAsync(
            "Delete Synonym",
            $"Delete synonym '{synonym.SynonymName}'?",
            "Deleting synonym...",
            ct => _orchestrator.DeleteSynonymAsync(synonym.SynonymsId, ct));

        // --- IMPORT BATCHES (Audit Logs) ---
        [RelayCommand]
        public Task RevertBatchAsync(ImportBatch? batch) => batch == null ? Task.CompletedTask : ExecuteConfirmedMutationAsync(
            "CRITICAL: Revert Import Batch",
            $"Reverting batch #{batch.Id} ('{batch.FileName}') will PERMANENTLY delete all extracted transactions imported in this batch and wipe the audit log. This cannot be undone. Are you certain?",
            "Reverting import batch...",
            ct => _transactionOrchestrator.RevertImportBatchAsync(batch.Id, ct),
            forceRefreshTab: TaxonomyTab.ImportBatches);

        // --- USER SETTINGS ---
        [RelayCommand]
        public void UpdateUserSetting(UserSetting? setting)
        {
            if (setting != null && !string.IsNullOrWhiteSpace(setting.SettingKey))
                _broker.Send(new ShowEntityFormModalMessage(DomainEntity.UserSetting, FormMode.Update, EntityKey: setting.SettingKey));
        }

        // =========================================================================
        // 12. REACTIVE BROKER SYNCHRONIZATION (Dirty-Tab Driven, Zero async void)
        // =========================================================================

        private void OnEntityChanged(object message)
        {
            if (_isDisposed) return;
            _ = HandleEntityChangedAsync(message);
        }

        private async Task HandleEntityChangedAsync(object message)
        {
            try
            {
                DomainEntity entityType = message switch
                {
                    EntitySavedMessage saved => saved.EntityType,
                    EntityUpdatedMessage updated => updated.EntityType,
                    EntityDeletedMessage deleted => deleted.EntityType,
                    _ => throw new InvalidOperationException("Unknown domain message.")
                };

                // Mark the mutated tab AND all relational downstream tabs as dirty.
                // Example: renaming an Entity invalidates both Entities and Accounts;
                // deleting a Category invalidates Categories, SubCategories, and Tags.
                var impactedTabs = entityType switch
                {
                    DomainEntity.Category => new[] { TaxonomyTab.Categories, TaxonomyTab.SubCategories, TaxonomyTab.Tags },
                    DomainEntity.SubCategory => new[] { TaxonomyTab.SubCategories, TaxonomyTab.Tags },
                    DomainEntity.Tag => new[] { TaxonomyTab.Tags, TaxonomyTab.TagRules },
                    DomainEntity.Payee => new[] { TaxonomyTab.Payees },
                    DomainEntity.Account => new[] { TaxonomyTab.Accounts },
                    DomainEntity.Entity => new[] { TaxonomyTab.Entities, TaxonomyTab.Accounts },
                    DomainEntity.TagRule => new[] { TaxonomyTab.TagRules },
                    DomainEntity.Synonym => new[] { TaxonomyTab.Synonyms },
                    DomainEntity.ImportBatch => new[] { TaxonomyTab.ImportBatches },
                    DomainEntity.UserSetting => new[] { TaxonomyTab.UserSettings },
                    _ => Array.Empty<TaxonomyTab>()
                };

                foreach (var tab in impactedTabs)
                    _dirtyTabs[tab] = 0;

                // Refresh immediately ONLY if the user is currently looking at an impacted tab.
                // All other impacted tabs will lazily reload the next time the user clicks them.
                if (_isInitialized && impactedTabs.Contains(SelectedTab))
                    await LoadTabCoreAsync(SelectedTab, refreshMetadata: true);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to synchronize taxonomy tab after domain change.");
            }
        }

        // =========================================================================
        // 13. LOADING OVERLAY HELPERS & DISPOSAL
        // =========================================================================

        private void ShowOverlay(string message)
        {
            _isOverlayActive = true;
            _broker.Send(new ShowLoadingOverlayMessage(message));
        }

        private void HideOverlay()
        {
            if (_isOverlayActive)
            {
                _isOverlayActive = false;
                _broker.Send(new HideLoadingOverlayMessage());
            }
        }

        private void LogBackgroundError(Exception ex)
            => _logger.LogError(ex, "Unhandled error inside debounced taxonomy search.");

        public override void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            _inMemorySearchDebounce.Dispose();
            _serverSearchDebounce.Dispose();

            foreach (var kvp in _tabCts)
            {
                try { kvp.Value.Cancel(); } catch (ObjectDisposedException) { }
            }
            _tabCts.Clear();

            try { _viewCts.Cancel(); } catch (ObjectDisposedException) { }
            HideOverlay();

            base.Dispose();
            GC.SuppressFinalize(this);
        }
    }
}