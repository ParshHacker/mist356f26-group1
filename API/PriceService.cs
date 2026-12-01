using System.Globalization;

namespace InflationApi;

/// <summary>
/// What the app can do, in one place. The web endpoints (used by the UI) and the agent's
/// tools both call these methods, so the form and the chat always give the same numbers.
/// </summary>
public class PriceService(IPriceRepository repo, Func<DateTime>? clock = null)
{
    public const int MaxMonthsAhead = 48;

    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");
    private static readonly HashSet<string> FillerWords = new() { "of", "the", "for", "per", "and", "an" };

    private DateTime Today => (clock?.Invoke() ?? DateTime.Today).Date;

    // ---------------------------------------------------------------- items

    /// <summary>Items whose name contains every word of the search. Empty search = all items.</summary>
    public IReadOnlyList<Item> SearchItems(string? search)
    {
        var items = repo.GetItems();
        var words = (search ?? "")
            .Split(new[] { ' ', ',', '.', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Stem)
            .Where(w => w.Length >= 2 && !FillerWords.Contains(w))
            .ToList();

        if (words.Count == 0) return items;
        return items.Where(i => words.All(w => i.Name.Contains(w, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    public Item? GetItem(Guid itemId) => repo.GetItems().FirstOrDefault(i => i.ItemId == itemId);

    /// <summary>An exact name match, or the only item the text matches. Null when zero or several match.</summary>
    public Item? FindItem(string name)
    {
        name = (name ?? "").Trim();
        Item? exact = repo.GetItems().FirstOrDefault(i => i.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;

        var matches = SearchItems(name);
        return matches.Count == 1 ? matches[0] : null;
    }

    public static ItemInfo Describe(Item item) =>
        new(item.ItemId, item.Name, item.Category, item.Unit, Money(item.LastPrice), MonthName(item.LastPeriod));

    /// <summary>The newest month the reference data covers, e.g. "July 2026".</summary>
    public string DataThrough()
    {
        var items = repo.GetItems();
        return items.Count == 0 ? "no data" : MonthName(items.Max(i => i.LastPeriod));
    }

    // ---------------------------------------------------------------- price check

    /// <summary>
    /// Judges a price paid today. <paramref name="quantity"/> is how many of the item's
    /// unit the price covered (2 gallons for $8.58 means quantity 2).
    /// The entry is saved to the user's history when a user is given.
    /// </summary>
    public PriceCheckResult Check(Item item, decimal pricePaid, decimal quantity, AppUser? user)
    {
        if (pricePaid <= 0) throw new ArgumentException("Enter a price greater than zero.");
        if (pricePaid > 1_000_000) throw new ArgumentException("That price is too large. Check it for a typo.");
        if (quantity <= 0) throw new ArgumentException("Enter a quantity greater than zero.");
        if (quantity > 10_000) throw new ArgumentException("That quantity is too large. Check it for a typo.");

        // Rounded the way it will be shown, so the verdict, the history, and the screen all agree.
        decimal perUnit = Money(pricePaid / quantity);
        if (perUnit <= 0)
            throw new ArgumentException("That is less than a tenth of a cent per unit. Check the price and quantity.");

        DateTime today = Today;
        Estimate estimate = PriceEngine.EstimateAt(repo.GetHistory(item.ItemId), today);
        var (verdict, percentDiff) = PriceEngine.Judge(perUnit, estimate);

        bool saved = false;
        if (user is not null)
        {
            repo.SaveUserPrice(user, item, today, perUnit);
            saved = true;
        }

        return new PriceCheckResult(
            item.Name, item.Unit, today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            pricePaid, quantity, perUnit,
            estimate.Price, estimate.Low, estimate.High, estimate.BandPercent,
            percentDiff, verdict,
            !estimate.IsActual, MonthName(today), MonthName(estimate.DataThrough),
            saved);
    }

    // ---------------------------------------------------------------- forecast

    public ForecastResult Predict(Item item, int monthsAhead)
    {
        if (monthsAhead < 0 || monthsAhead > MaxMonthsAhead)
            throw new ArgumentException($"Choose between 0 and {MaxMonthsAhead} months ahead.");

        var history = repo.GetHistory(item.ItemId);
        DateTime today = Today;
        DateTime target = new DateTime(today.Year, today.Month, 1).AddMonths(monthsAhead);

        Estimate now = PriceEngine.EstimateAt(history, today);
        Estimate then = PriceEngine.EstimateAt(history, target);

        decimal change = now.Price == 0 ? 0 : Math.Round((then.Price - now.Price) / now.Price * 100, 1);

        return new ForecastResult(
            item.Name, item.Unit, monthsAhead, MonthName(target),
            now.Price, then.Price, change,
            then.Low, then.High, then.BandPercent,
            MonthName(then.DataThrough));
    }

    /// <summary>Published prices plus a month-by-month forecast, for the chart.</summary>
    public SeriesResult Series(Item item, int monthsAhead)
    {
        if (monthsAhead < 0 || monthsAhead > MaxMonthsAhead)
            throw new ArgumentException($"Choose between 0 and {MaxMonthsAhead} months ahead.");

        var history = repo.GetHistory(item.ItemId);
        if (history.Count == 0)
            throw new InvalidOperationException($"There is no price data for {item.Name}.");

        int lastMonth = PriceEngine.MonthIndex(history[^1].Period);
        int currentMonth = PriceEngine.MonthIndex(Today);
        int endMonth = Math.Max(currentMonth, lastMonth) + monthsAhead;

        var published = history.Select(p => new SeriesPoint(MonthKey(p.Period), p.Price)).ToList();

        var forecast = new List<SeriesPoint>();
        for (int month = lastMonth + 1; month <= endMonth; month++)
        {
            DateTime date = PriceEngine.MonthStart(month);
            Estimate estimate = PriceEngine.EstimateAt(history, date);
            forecast.Add(new SeriesPoint(MonthKey(date), estimate.Price, estimate.Low, estimate.High));
        }

        return new SeriesResult(item.Name, item.Unit, MonthKey(history[^1].Period),
                                MonthKey(PriceEngine.MonthStart(currentMonth)), published, forecast);
    }

    // ---------------------------------------------------------------- history

    /// <summary>
    /// The user's logged prices, newest first, each judged against the reference data
    /// for the month it was logged. Verdicts are worked out fresh on every call, so
    /// they sharpen once BLS publishes that month.
    /// </summary>
    public IReadOnlyList<HistoryEntry> History(AppUser user, int limit = 50)
    {
        var reference = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);
        foreach (Item item in repo.GetItems()) reference[item.Name] = item;

        var histories = new Dictionary<Guid, IReadOnlyList<PricePoint>>();
        var entries = new List<HistoryEntry>();

        foreach (UserPrice logged in repo.GetUserPrices(user).Take(limit))
        {
            string date = logged.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            Estimate? estimate = null;

            if (reference.TryGetValue(logged.ItemName, out Item? item))
            {
                if (!histories.TryGetValue(item.ItemId, out var history))
                    histories[item.ItemId] = history = repo.GetHistory(item.ItemId);
                try { estimate = PriceEngine.EstimateAt(history, logged.Date); }
                catch (InvalidOperationException) { /* logged before the data starts: no verdict */ }
            }

            decimal paid = Money(logged.PricePerUnit);
            if (estimate is null)
            {
                entries.Add(new HistoryEntry(logged.ItemName, logged.Unit, date, paid, null, null, null));
                continue;
            }

            var (verdict, percentDiff) = PriceEngine.Judge(paid, estimate);
            entries.Add(new HistoryEntry(logged.ItemName, logged.Unit, date, paid, estimate.Price, percentDiff, verdict));
        }

        return entries;
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>The one rounding rule, shared with the engine.</summary>
    public static decimal Money(decimal value) => PriceEngine.Money(value);

    private static string MonthName(DateTime date) => date.ToString("MMMM yyyy", English);

    private static string MonthKey(DateTime date) => date.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    /// <summary>
    /// Crude singular form so "eggs", "tomatoes" and "strawberry" all find their item.
    /// An ending is only dropped when at least three letters are left ("gas" stays "gas").
    /// The item picker in UI/app.js uses the same rule.
    /// </summary>
    private static string Stem(string word)
    {
        word = word.ToLowerInvariant();
        foreach (string ending in new[] { "ies", "es", "s", "y" })
        {
            if (word.EndsWith(ending, StringComparison.Ordinal))
                return word.Length - ending.Length >= 3 ? word[..^ending.Length] : word;
        }
        return word;
    }
}
