namespace InflationApi;

/// <summary>
/// Everything the app needs from storage. There are two versions:
///   CsvPriceRepository        reads Data/us_average_prices_monthly.csv (no database needed)
///   SqlServerPriceRepository  reads and writes the tables in Data/InflationData.SQL
/// Program.cs picks one from the settings. Nothing else in the app knows which is in use.
/// </summary>
public interface IPriceRepository
{
    /// <summary>Short label shown in the UI, e.g. "SQL Server".</summary>
    string Description { get; }

    /// <summary>Reference items that still have recent BLS data, sorted by name.</summary>
    IReadOnlyList<Item> GetItems();

    /// <summary>Monthly BLS prices for a reference item, oldest first.</summary>
    IReadOnlyList<PricePoint> GetHistory(Guid itemId);

    /// <summary>Null when there is no such account.</summary>
    AppUser? FindUser(string username);

    /// <summary>
    /// Logs what a user paid per unit. One price per user, item, and day: saving again
    /// on the same day replaces the earlier price.
    /// </summary>
    void SaveUserPrice(AppUser user, Item item, DateTime date, decimal pricePerUnit);

    /// <summary>Everything a user has logged, newest first.</summary>
    IReadOnlyList<UserPrice> GetUserPrices(AppUser user);
}

/// <summary>Rules about the BLS reference data that both repositories share.</summary>
public static class ReferenceData
{
    /// <summary>
    /// The account that owns the BLS reference items in the database. ITEM.UserID is
    /// required, so shared reference items need an owner; Data/load_bls_prices.SQL creates it.
    /// </summary>
    public const string OwnerUsername = "bls_reference";

    /// <summary>
    /// BLS stops publishing some items. An item whose newest price is more than a year
    /// older than the newest price in the whole data set is treated as discontinued.
    /// </summary>
    public static List<Item> CurrentOnly(IEnumerable<Item> items)
    {
        var all = items.ToList();
        if (all.Count == 0) return all;

        DateTime cutoff = all.Max(i => i.LastPeriod).AddMonths(-12);
        return all.Where(i => i.LastPeriod >= cutoff)
                  .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
                  .ToList();
    }

    /// <summary>
    /// Maps the category in the BLS CSV (Beef, Fruit, Energy, ...) onto the categories the
    /// ITEM table allows. Keep in step with Data/make_load_script.py.
    /// </summary>
    public static string MapCategory(string csvCategory, string itemName)
    {
        if (!csvCategory.Equals("Energy", StringComparison.OrdinalIgnoreCase))
            return "Food and Beverages";

        bool motorFuel = itemName.Contains("gasoline", StringComparison.OrdinalIgnoreCase)
                      || itemName.Contains("diesel", StringComparison.OrdinalIgnoreCase);
        return motorFuel ? "Transportation" : "Housing";
    }
}
