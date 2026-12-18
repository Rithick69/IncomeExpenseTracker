using System;
using System.Collections.Generic;

namespace IncomeExpenditureTracker.Models;

/// <summary>
/// Standardized server-side pagination and filtering contract for Master Data tabs
/// (Payees, TagRules, Synonyms, ImportBatches).
/// Keeps every Entity Service and MasterDataOrchestrator signature uniform.
/// </summary>
public sealed record TaxonomyPageRequest
{
    /// <summary>Free-text search query (escaped for SQLite LIKE inside the service).</summary>
    public string? SearchText { get; init; }

    /// <summary>Optional primary dropdown filter (e.g., "High Priority", "Standard Priority", or Category name).</summary>
    public string? PrimaryFilter { get; init; }

    /// <summary>Optional multi-select filter values (e.g., selected Tag names or Synonym FieldTypes).</summary>
    public IReadOnlyList<string>? SelectedFilters { get; init; }

    /// <summary>Optional second multi-select filter (e.g., SubCategory names on the Tags tab).</summary>
    public IReadOnlyList<string>? SecondarySelectedFilters { get; init; }

    /// <summary>Number of rows to fetch per page (clamped to a safe range in the service).</summary>
    public int Limit { get; init; } = 50;

    /// <summary>Zero-based row offset for SQLite OFFSET pagination.</summary>
    public int Offset { get; init; } = 0;

    /// <summary>Returns a normalized copy with safe bounds so services never accept negative offsets or huge limits.</summary>
    public TaxonomyPageRequest Normalize() => this with
    {
        SearchText = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText.Trim(),
        PrimaryFilter = string.IsNullOrWhiteSpace(PrimaryFilter) || PrimaryFilter == "All" ? null : PrimaryFilter.Trim(),
        Limit = Math.Clamp(Limit, 1, 500),
        Offset = Math.Max(0, Offset)
    };
}