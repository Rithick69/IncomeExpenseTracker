namespace IncomeExpenditureTracker.Services.Helpers;

/// <summary>
/// Escapes SQLite LIKE wildcard characters (%, _, \) so user search terms
/// like "50% off" or "HDFC_SAVINGS" match literally when paired with ESCAPE '\'.
/// </summary>
public static class SqlLikeHelper
{
    public static string ToContainsPattern(string input)
    {
        var escaped = input
            .Replace(@"\", @"\\")
            .Replace("%", @"\%")
            .Replace("_", @"\_");

        return $"%{escaped}%";
    }
}