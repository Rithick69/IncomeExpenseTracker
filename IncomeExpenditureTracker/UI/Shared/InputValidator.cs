using System;
using System.Globalization;
using System.Linq;

namespace IncomeExpenditureTracker.UI.Shared;

/// <summary>
/// Immutable result returned by InputValidator checks.
/// Carries the parsed/sanitized value on success or a user-facing error message on failure.
/// </summary>
public readonly record struct ValidationResult<T>(bool IsValid, T Value, string? ErrorMessage)
{
    public static ValidationResult<T> Success(T value) => new(true, value, null);
    public static ValidationResult<T> Failure(string errorMessage, T fallback = default!) => new(false, fallback, errorMessage);
}

/// <summary>
/// Globally shared input validation utility for Ledger, Import Hub, Taxonomy, and Simulator screens.
/// Enforces deterministic checks for strings, taxonomy names, decimals/currency, integers, and dates.
/// </summary>
public static class InputValidator
{
    // Characters disallowed in taxonomy labels (Tags, Payees, Entities, Account Names)
    private static readonly char[] DisallowedTaxonomyChars = { '<', '>', '{', '}', '|', '\\', '^', '`' };

    // Sensible default financial date bounds (overrideable for long-term Simulators)
    public static readonly DateTimeOffset DefaultMinFinancialDate = new(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // =========================================================================
    // 1. STRING & TAXONOMY VALIDATION
    // =========================================================================

    /// <summary>
    /// Validates and sanitizes general text inputs (e.g., Memo, Notes, Descriptions).
    /// Rejects invisible control characters and enforces length bounds.
    /// </summary>
    public static ValidationResult<string> ValidateText(
        string? input,
        string fieldName,
        bool isRequired = false,
        int minLength = 0,
        int maxLength = 250,
        bool allowNewlines = false)
    {
        var trimmed = input?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(trimmed))
        {
            return isRequired
                ? ValidationResult<string>.Failure($"{fieldName} is required.", string.Empty)
                : ValidationResult<string>.Success(string.Empty);
        }

        if (HasInvalidControlCharacters(trimmed, allowNewlines))
            return ValidationResult<string>.Failure($"{fieldName} contains unsupported control characters.", trimmed);

        if (trimmed.Length < minLength)
            return ValidationResult<string>.Failure($"{fieldName} must be at least {minLength} characters.", trimmed);

        if (trimmed.Length > maxLength)
            return ValidationResult<string>.Failure($"{fieldName} cannot exceed {maxLength} characters (currently {trimmed.Length}).", trimmed);

        return ValidationResult<string>.Success(trimmed);
    }

    /// <summary>
    /// Validates single-line taxonomy identifiers (Tags, Payees, Account/Entity Names).
    /// Disallows newlines, control characters, and reserved structural symbols.
    /// </summary>
    public static ValidationResult<string> ValidateTaxonomyName(
        string? input,
        string fieldName,
        bool isRequired = false,
        int maxLength = 60)
    {
        var baseResult = ValidateText(input, fieldName, isRequired, minLength: 0, maxLength: maxLength, allowNewlines: false);
        if (!baseResult.IsValid || string.IsNullOrEmpty(baseResult.Value))
            return baseResult;

        if (baseResult.Value.IndexOfAny(DisallowedTaxonomyChars) >= 0)
            return ValidationResult<string>.Failure($"{fieldName} contains invalid characters (<, >, {{, }}, |, \\, ^, `).", baseResult.Value);

        return baseResult;
    }

    /// <summary>
    /// Sanitizes search bar input by stripping control characters and enforcing a max length.
    /// </summary>
    public static ValidationResult<string> ValidateSearchQuery(string? input, int maxLength = 100)
    {
        return ValidateText(input, "Search", isRequired: false, minLength: 0, maxLength: maxLength, allowNewlines: false);
    }

    // =========================================================================
    // 2. NUMERIC & CURRENCY VALIDATION (Ledger, Import Hub & Simulators)
    // =========================================================================

    /// <summary>
    /// Parses and validates a decimal string (currency amounts, interest rates, percentages).
    /// Supports standard grouping separators while enforcing range and decimal precision.
    /// </summary>
    public static ValidationResult<decimal> ValidateDecimal(
        string? input,
        string fieldName,
        bool isRequired = true,
        decimal min = 0m,
        decimal max = 999_999_999_999.99m,
        int maxDecimalPlaces = 2,
        bool allowZero = true)
    {
        var trimmed = input?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(trimmed))
        {
            return isRequired
                ? ValidationResult<decimal>.Failure($"{fieldName} is required.", 0m)
                : ValidationResult<decimal>.Success(0m);
        }

        if (!decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.CurrentCulture, out decimal parsed) &&
            !decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.InvariantCulture, out parsed))
        {
            return ValidationResult<decimal>.Failure($"{fieldName} must be a valid number.", 0m);
        }

        if (parsed < min)
            return ValidationResult<decimal>.Failure($"{fieldName} cannot be less than {min:N2}.", parsed);

        if (!allowZero && parsed == 0m)
            return ValidationResult<decimal>.Failure($"{fieldName} must be greater than 0.", parsed);

        if (parsed > max)
            return ValidationResult<decimal>.Failure($"{fieldName} cannot exceed {max:N2}.", parsed);

        if (CountDecimalPlaces(parsed) > maxDecimalPlaces)
            return ValidationResult<decimal>.Failure($"{fieldName} can have at most {maxDecimalPlaces} decimal places.", parsed);

        return ValidationResult<decimal>.Success(parsed);
    }

    /// <summary>
    /// Parses and validates an integer string (e.g., simulator tenure months/years, compounding periods).
    /// </summary>
    public static ValidationResult<int> ValidateInt(
        string? input,
        string fieldName,
        bool isRequired = true,
        int min = 0,
        int max = int.MaxValue)
    {
        var trimmed = input?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(trimmed))
        {
            return isRequired
                ? ValidationResult<int>.Failure($"{fieldName} is required.", 0)
                : ValidationResult<int>.Success(0);
        }

        if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            return ValidationResult<int>.Failure($"{fieldName} must be a whole number.", 0);

        if (parsed < min || parsed > max)
            return ValidationResult<int>.Failure($"{fieldName} must be between {min} and {max}.", parsed);

        return ValidationResult<int>.Success(parsed);
    }

    /// <summary>
    /// Enforces mutual exclusion between Debit and Credit on a single ledger transaction.
    /// </summary>
    public static ValidationResult<bool> ValidateDebitCreditPair(decimal debit, decimal credit, bool requireNonZero = true)
    {
        if (debit < 0m || credit < 0m)
            return ValidationResult<bool>.Failure("Debit and Credit amounts cannot be negative.", false);

        if (debit > 0m && credit > 0m)
            return ValidationResult<bool>.Failure("Enter either a Debit or a Credit amount, not both.", false);

        if (requireNonZero && debit == 0m && credit == 0m)
            return ValidationResult<bool>.Failure("Enter a positive Debit or Credit amount.", false);

        return ValidationResult<bool>.Success(true);
    }

    // =========================================================================
    // 3. DATE & DATE RANGE VALIDATION
    // =========================================================================

    /// <summary>
    /// Validates a single date against optional minimum and maximum bounds.
    /// </summary>
    public static ValidationResult<DateTimeOffset?> ValidateDate(
        DateTimeOffset? date,
        string fieldName,
        bool isRequired = true,
        DateTimeOffset? minDate = null,
        DateTimeOffset? maxDate = null)
    {
        if (!date.HasValue)
        {
            return isRequired
                ? ValidationResult<DateTimeOffset?>.Failure($"{fieldName} is required.", null)
                : ValidationResult<DateTimeOffset?>.Success(null);
        }

        var lower = minDate ?? DefaultMinFinancialDate;
        var upper = maxDate ?? DateTimeOffset.Now.AddYears(10);

        if (date.Value.Date < lower.Date)
            return ValidationResult<DateTimeOffset?>.Failure($"{fieldName} cannot be earlier than {lower:dd-MMM-yyyy}.", date);

        if (date.Value.Date > upper.Date)
            return ValidationResult<DateTimeOffset?>.Failure($"{fieldName} cannot be later than {upper:dd-MMM-yyyy}.", date);

        return ValidationResult<DateTimeOffset?>.Success(date);
    }

    /// <summary>
    /// Validates that StartDate is not after EndDate when both are selected.
    /// </summary>
    public static ValidationResult<bool> ValidateDateRange(DateTimeOffset? startDate, DateTimeOffset? endDate)
    {
        if (startDate.HasValue && endDate.HasValue && startDate.Value.Date > endDate.Value.Date)
        {
            return ValidationResult<bool>.Failure("Start Date cannot be after End Date.", false);
        }

        return ValidationResult<bool>.Success(true);
    }

    // =========================================================================
    // PRIVATE HELPERS
    // =========================================================================

    private static bool HasInvalidControlCharacters(string text, bool allowNewlines)
    {
        foreach (char c in text)
        {
            if (char.IsControl(c))
            {
                if (allowNewlines && (c == '\r' || c == '\n' || c == '\t'))
                    continue;

                return true;
            }
        }
        return false;
    }

    private static int CountDecimalPlaces(decimal value)
    {
        // Strip trailing zeros before inspecting the scale bits (bits[3] bits 16..23)
        decimal normalized = value / 1.000000000000000000000000000000000m;
        int[] bits = decimal.GetBits(normalized);
        return (bits[3] >> 16) & 0xFF;
    }
}