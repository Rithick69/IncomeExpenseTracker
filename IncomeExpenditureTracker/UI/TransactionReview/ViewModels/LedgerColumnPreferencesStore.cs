using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace IncomeExpenditureTracker.UI.TransactionReview;

public sealed class LedgerColumnPreferences
{
    public Dictionary<string, bool> Visibility { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> DisplayOrder { get; set; } = new();
}

internal static class LedgerColumnPreferencesStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "IncomeExpenditureTracker",
        "ledger-column-preferences.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static LedgerColumnPreferences Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return new LedgerColumnPreferences();

            var json = File.ReadAllText(FilePath);
            var prefs = JsonSerializer.Deserialize<LedgerColumnPreferences>(json, JsonOptions);
            if (prefs == null)
                return new LedgerColumnPreferences();

            prefs.Visibility = new Dictionary<string, bool>(
                prefs.Visibility ?? new(), StringComparer.OrdinalIgnoreCase);
            prefs.DisplayOrder ??= new List<string>();
            return prefs;
        }
        catch
        {
            return new LedgerColumnPreferences();
        }
    }

    public static void SaveVisibility(IEnumerable<ColumnToggleOption> options)
    {
        var prefs = Load();
        prefs.Visibility = options.ToDictionary(
            o => o.Key,
            o => o.IsVisible,
            StringComparer.OrdinalIgnoreCase);

        Write(prefs);
    }

    public static void SaveDisplayOrder(IEnumerable<string> orderedKeys)
    {
        var prefs = Load();
        prefs.DisplayOrder = orderedKeys.ToList();
        Write(prefs);
    }

    public static void Reset()
    {
        try
        {
            if (File.Exists(FilePath))
                File.Delete(FilePath);
        }
        catch
        {
            // Non-critical UI preference; fail silently
        }
    }

    private static void Write(LedgerColumnPreferences prefs)
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            File.WriteAllText(FilePath, JsonSerializer.Serialize(prefs, JsonOptions));
        }
        catch
        {
            // Non-critical UI preference; fail silently
        }
    }
}