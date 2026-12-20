using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using IncomeExpenditureTracker.Models;

namespace IncomeExpenditureTracker.Services.Orchestration;

/// <summary>
/// The central UI facade for Master Data Management.
/// Abstracts all CRUD operations and coordinates cross-service referential integrity.
/// Hides underlying SQLite transactions (conn, tx) from the Avalonia ViewModels.
///
/// Future-Proofing the UI Layer
/// Orchestrators act as the strict UI facades for Avalonia ViewModels.
/// In UI development, if a user clicks "Update" but then immediately navigates away to a different screen or hits "Cancel,"
/// the ViewModel can fire a cancellation token.By having ct = default in orchestrator now,
/// UI layer can safely pass that token in.
/// Later, when you decide to pass that token all the way down to Dapper / SQLite, you won't have to break your UI code or interface contracts to do it.
/// </summary>
public interface IMasterDataOrchestrator
{

    // =========================================================================
    // VALIDATION SERVICES (New)
    // =========================================================================

    #region Validation Services

    /// <summary>
    /// Executes a lightweight, read-only check to verify if a property value is unique in the database.
    /// Essential for real-time debounced UI validation (INotifyDataErrorInfo) before form submission.
    /// </summary>
    /// <param name="entityType">The table/entity to query.</param>
    /// <param name="propertyName">The specific column (e.g., "Name", "AccountNumber").</param>
    /// <param name="value">The user input to check.</param>
    /// <param name="excludeId">Optional ID to ignore during the check (used when updating existing records).</param>
    /// <param name="ct">Cancellation token for debounce aborting.</param>
    Task<bool> IsUniqueAsync(DomainEntity entityType, string propertyName, string value, int? excludeId = null, CancellationToken ct = default);

    /// <summary>
    /// Executes a read-only check for composite unique constraints (e.g., UNIQUE(FieldType, Synonym, Category)).
    /// </summary>
    Task<bool> IsUniqueAsync(DomainEntity entityType, Dictionary<string, object> properties, int? excludeId = null, CancellationToken ct = default);

    #endregion

    // =========================================================================
    // HIERARCHY RETRIEVAL (Additions to existing regions)
    // =========================================================================

    #region Hierarchy Retrieval

    // Add to Tag Management Region:
    /// <summary>
    /// Retrieves all tags enriched with their full Category and SubCategory string hierarchies.
    /// Used by the Data & Taxonomy grid to support multi-column dropdown filtering.
    /// </summary>
    Task<IEnumerable<TagHierarchyDto>> GetAllTagsWithHierarchyAsync(CancellationToken ct = default);

    // Add to SubCategory Management Region:
    /// <summary>
    /// Retrieves all SubCategories mapped to their parent Category strings.
    /// </summary>
    Task<IEnumerable<SubCategoryHierarchyDto>> GetAllSubCategoriesWithHierarchyAsync(CancellationToken ct = default);

    // Add to Tag Rule Management Region:
    /// <summary>
    /// Retrieves all tag rules enriched with their associated Tag, SubCategory, and Category strings.
    /// Used for zero-latency UI filtering in the Data Management grid.
    /// </summary>
    Task<IEnumerable<TagRuleHierarchyDto>> GetAllTagRulesWithHierarchyAsync(CancellationToken ct = default);

    #endregion

    // =========================================================================
    // IMPORTBATCH SERVICES
    // =========================================================================

    #region ImportBatch Services

    Task<List<ImportBatch>> GetAllImportBatchesAsync(CancellationToken ct = default);

    Task<PagedResult<ImportBatch>> GetPagedImportBatchesAsync(TaxonomyPageRequest request, CancellationToken ct = default);

    #endregion

    // =========================================================================
    // CATEGORY MANAGEMENT
    // =========================================================================

    #region Category Management

    Task<List<Category>> GetAllCategoriesAsync(CancellationToken ct = default);
    Task<int> GetOrCreateCategoryAsync(string name, CancellationToken ct = default);
    Task UpdateCategoryAsync(Category category, CancellationToken ct = default);

    /// <summary>
    /// Re-parents child SubCategories to NULL or empty Category, then deletes the target Category.
    /// Executes under a single atomic SQLite transaction.
    /// </summary>
    Task DeleteCategorySafeAsync(int categoryId, CancellationToken ct = default);

    #endregion

    // =========================================================================
    // SUBCATEGORY MANAGEMENT
    // =========================================================================

    #region SubCategory Management

    Task<List<SubCategory>> GetAllSubCategoriesAsync(CancellationToken ct = default);
    Task<List<SubCategory>> GetSubCategoriesByCategoryIdAsync(int categoryId, CancellationToken ct = default);
    Task<int> GetOrCreateSubCategoryAsync(string name, int? categoryId, CancellationToken ct = default);
    Task UpdateSubCategoryAsync(SubCategory subCategory, CancellationToken ct = default);

    /// <summary>
    /// Re-parents child Tags to a NULL or empty SubCategory, then deletes the target SubCategory.
    /// Executes under a single atomic SQLite transaction.
    /// </summary>
    Task DeleteSubCategorySafeAsync(int subCategoryId, CancellationToken ct = default);

    #endregion

    // =========================================================================
    // TAG MANAGEMENT
    // =========================================================================

    #region Tag Management

    Task<List<Tag>> GetAllTagsAsync(CancellationToken ct = default);
    Task<int> GetOrCreateTagAsync(string name, int? subCategoryId = null, CancellationToken ct = default);

    Task<PagedResult<TagHierarchyDto>> GetPagedTagsAsync(TaxonomyPageRequest request, CancellationToken ct = default);
    Task<(IReadOnlyList<string> Categories, IReadOnlyList<string> SubCategories)> GetTagFilterMetadataAsync(
        IReadOnlyList<string>? selectedCategories = null,
        CancellationToken ct = default);
    Task UpdateTagAsync(int tagId, string name, int? subCategoryId = null, CancellationToken ct = default);

    /// <summary>
    /// Re-parents historical Transactions to a fallback Tag, deletes associated TagRules,
    /// and then deletes the target Tag. Executes under a single atomic SQLite transaction.
    /// </summary>
    Task DeleteTagSafeAsync(int tagId, CancellationToken ct = default);


    Task<Tag?> GetTagByIdAsync(int id, CancellationToken ct = default);
    Task<IReadOnlyList<Tag>> SearchTagsAsync(string query, int limit = 25, CancellationToken ct = default);

    Task<Dictionary<string, int>> GetTagIdsByNamesAsync(IEnumerable<string> names, CancellationToken ct = default);

    #endregion

    // =========================================================================
    // TAG RULE MANAGEMENT
    // =========================================================================

    #region Tag Rule Management

    Task<RuleBookSnapshot> GetRuleBookSnapshotAsync(CancellationToken ct = default);
    Task<int> AddTagRuleAsync(string keyword, int tagId, CancellationToken ct = default);
    Task UpdateTagRuleAsync(int ruleId, string keyword, int tagId, CancellationToken ct = default);
    Task DeleteTagRuleAsync(int ruleId, CancellationToken ct = default);
    Task DeleteTagRulesByKeywordsAsync(IEnumerable<string> keywords, int tagId, CancellationToken ct = default);

    Task<PagedResult<TagRuleHierarchyDto>> GetPagedTagRulesAsync(TaxonomyPageRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<string>> GetDistinctRuleTagNamesAsync(CancellationToken ct = default);

    Task<TagRuleHierarchyDto?> GetTagRuleByIdAsync(int ruleId, CancellationToken ct = default);

    #endregion

    // =========================================================================
    // ENTITY MANAGEMENT (Institutions / Merchants)
    // =========================================================================

    #region Entity Management

    Task<List<Entity>> GetAllEntitiesAsync(CancellationToken ct = default);
    Task<int> GetOrCreateEntityAsync(string name, string? country = null, CancellationToken ct = default);
    Task UpdateEntityAsync(Entity entity, CancellationToken ct = default);

    /// <summary>
    /// Attempts to delete an Entity (Institution).
    /// </summary>
    Task DeleteEntityAsync(int entityId, CancellationToken ct = default);

    /// <summary>
    /// Merges a duplicate Entity into a target Entity by re-parenting all child Accounts,
    /// then deletes the source Entity. Executes atomically.
    /// </summary>
    Task MergeEntitiesAsync(int sourceEntityId, int targetEntityId, CancellationToken ct = default);

    #endregion

    // =========================================================================
    // ACCOUNT MANAGEMENT
    // =========================================================================

    #region Account Management

    Task<List<Account>> GetAllAccountsAsync(CancellationToken ct = default);
    Task<List<Account>> GetAccountsByEntityIdAsync(int entityId, CancellationToken ct = default);
    Task<int> GetOrCreateAccountAsync(Account account, CancellationToken ct = default);
    Task UpdateAccountAsync(Account account, CancellationToken ct = default);

    Task<IReadOnlyList<AccountDisplayDto>> GetAccountDisplaysAsync(CancellationToken ct = default);

    /// <summary>
    /// Attempts to delete an Account.
    /// Throws InvalidOperationException (Hard Block) if historical transactions exist.
    /// </summary>
    Task DeleteAccountAsync(int accountId, CancellationToken ct = default);

    #endregion

    // =========================================================================
    // SYNONYM MANAGEMENT
    // =========================================================================

    #region Synonym Management

    Task<IEnumerable<Synonyms>> GetAllSynonymsAsync(CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, Synonyms>> GetSynonymsByCategoryAsync(string category, CancellationToken ct = default);
    Task LearnFromCorrectionAsync(string rawSynonym, string fieldType, string category, CancellationToken ct = default);
    Task AddSynonymAsync(Synonyms synonym, CancellationToken ct = default);
    Task UpdateSynonymAsync(Synonyms synonym, CancellationToken ct = default);
    Task DeleteSynonymAsync(int id, CancellationToken ct = default);
    Task<SynonymsHierarchyDto?> GetSynonymByIdAsync(int id, CancellationToken ct = default);

    Task<PagedResult<SynonymsHierarchyDto>> GetPagedSynonymsAsync(TaxonomyPageRequest request, CancellationToken ct = default);
    Task<(IReadOnlyList<string> Categories, IReadOnlyList<string> FieldTypes)> GetSynonymFilterMetadataAsync(string? category = null, CancellationToken ct = default);

    #endregion

    // =========================================================================
    // USER PREFERENCE MANAGEMENT
    // =========================================================================
    #region User Preference Management

    Task<string?> GetUserSettingsAsync(string key, CancellationToken ct = default);
    Task SetUserSettingAsync(string key, string value, CancellationToken ct = default);
    Task<List<UserSetting>> GetAllSettingsAsync(CancellationToken ct = default);

    #endregion

    // =========================================================================
    // PAYEE MANAGEMENT
    // =========================================================================
    #region Payee Management

    Task<IEnumerable<Payee>> GetAllPayeesAsync(CancellationToken ct = default);
    Task<Payee> CreatePayeeAsync(Payee payee, CancellationToken ct = default);
    Task UpdatePayeeAsync(Payee payee, CancellationToken ct = default);
    Task DeletePayeeAsync(int payeeId, CancellationToken ct = default);
    Task AddPayeeMappingAsync(string cleanedDescription, int payeeId, CancellationToken ct = default);
    Task MergePayeesAsync(int targetPayeeId, List<int> sourcePayeeIds, CancellationToken ct = default);

    Task<Payee?> GetPayeeByIdAsync(int id, CancellationToken ct = default);

    Task<PagedResult<Payee>> GetPagedPayeesAsync(TaxonomyPageRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<Payee>> SearchPayeesAsync(string query, int? excludeId = null, int limit = 25, CancellationToken ct = default);

    Task<Dictionary<string, int>> GetPayeeIdsByNamesAsync(IEnumerable<string> names, CancellationToken ct = default);

    #endregion
}