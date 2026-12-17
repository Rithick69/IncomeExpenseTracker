namespace IncomeExpenditureTracker.Models;

/// <summary>
/// Presentation-safe account projection. Raw account and card numbers are
/// masked directly in SQLite before materialization so they never enter UI memory.
/// </summary>
public sealed record AccountDisplayDto
{
    public int Id { get; init; }
    public int? EntityId { get; init; }
    public string InstitutionName { get; init; } = "Account";
    public string? AccountType { get; init; }
    public string? Currency { get; init; }
    public string MaskedNumber { get; init; } = string.Empty;

    public string? CreditLimit { get; init; }
    public bool HasAccountNumber { get; init; }
    public bool HasCardNumber { get; init; }

    /// <summary>Formatted label: "HDFC (Savings) •••• 1234"</summary>
    public string DisplayName
    {
        get
        {
            bool hasType = !string.IsNullOrWhiteSpace(AccountType);
            bool hasMask = !string.IsNullOrWhiteSpace(MaskedNumber);

            if (hasType && hasMask) return $"{InstitutionName} ({AccountType}) {MaskedNumber}";
            if (hasMask) return $"{InstitutionName} {MaskedNumber}";
            if (hasType) return $"{InstitutionName} ({AccountType})";
            return InstitutionName;
        }
    }

    /// <summary>Masks a raw account or card identifier for safe logging and broker notifications.</summary>
    public static string MaskIdentifier(string? cardNumber, string? accountNumber)
    {
        var raw = !string.IsNullOrWhiteSpace(cardNumber)
            ? cardNumber.Trim()
            : accountNumber?.Trim();

        if (string.IsNullOrWhiteSpace(raw)) return "Account";
        return raw.Length > 4 ? $"•••• {raw[^4..]}" : raw;
    }
}