using System.Globalization;

namespace InflationApi;

/// <summary>
/// Checks the data, the math, and the agent's tools with no AI, no browser, and no
/// writes to storage:
///     dotnet run -- --selftest
/// Prints every item with its expected price, then a list of pass/fail checks.
/// </summary>
public static class SelfTest
{
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

    public static bool Run(PriceService service, IPriceRepository repo, AppUser? user)
    {
        int failures = 0;
        void Expect(bool ok, string what)
        {
            Console.WriteLine($"  [{(ok ? " ok " : "FAIL")}] {what}");
            if (!ok) failures++;
        }

        var items = repo.GetItems();
        Console.WriteLine($"Data source: {repo.Description}");
        Console.WriteLine($"{items.Count} current items, data through {service.DataThrough()}");
        Console.WriteLine();

        // ---- 1. every item: latest BLS price, expected price today, 12-month forecast
        Console.WriteLine($"{"Item",-46} {"Unit",-20} {"Latest",8} {"Today",8} {"Fair +/-",9} {"12 months",10} {"+/-",6}");
        bool allSane = true;
        foreach (Item item in items)
        {
            ForecastResult now = service.Predict(item, 0);
            ForecastResult later = service.Predict(item, 12);
            Console.WriteLine(
                $"{Clip(item.Name, 46),-46} {Clip(item.Unit, 20),-20} {Dollars(item.LastPrice),8} {Dollars(now.PredictedPrice),8} " +
                $"{now.TypicalErrorPercent,8:0.0}% {Dollars(later.PredictedPrice),10} {later.TypicalErrorPercent,5:0.0}%");

            // A forecast a few months out should stay in the neighborhood of the latest price.
            if (now.PredictedPrice <= 0 || now.PredictedPrice < item.LastPrice * 0.5m || now.PredictedPrice > item.LastPrice * 1.5m)
                allSane = false;
        }
        Console.WriteLine();
        Console.WriteLine("Checks");
        Expect(items.Count > 0, "reference items loaded");
        Expect(allSane, "every item's expected price today is within 50% of its latest BLS price");

        // ---- 2. the engine returns the published price for a month BLS has published
        bool actualOk = true;
        foreach (Item item in items)
        {
            var history = repo.GetHistory(item.ItemId);
            Estimate estimate = PriceEngine.EstimateAt(history, item.LastPeriod);
            if (!estimate.IsActual || estimate.Price != PriceEngine.Money(item.LastPrice) || estimate.BandPercent != (decimal)PriceEngine.BaseBandPercent)
                actualOk = false;
        }
        Expect(actualOk, "a month with published data returns the published price and a 5% fair range");

        // ---- 3. verdicts, as a guest so nothing is written
        Item sample = service.FindItem("Milk, fresh, whole, fortified") ?? items[0];
        decimal expected = service.Predict(sample, 0).PredictedPrice;

        PriceCheckResult same = service.Check(sample, expected, 1, user: null);
        PriceCheckResult high = service.Check(sample, same.FairHigh * 1.2m, 1, user: null);
        PriceCheckResult low = service.Check(sample, same.FairLow * 0.8m, 1, user: null);
        PriceCheckResult two = service.Check(sample, expected * 2, 2, user: null);

        Expect(same.Verdict == Verdict.JustRight, $"paying the expected {Dollars(expected)} for {sample.Name} is JustRight");
        Expect(high.Verdict == Verdict.Overpaid, $"paying {Dollars(high.PricePaid)} is Overpaid ({high.PercentDiff:+0.0;-0.0}%)");
        Expect(low.Verdict == Verdict.Underpaid, $"paying {Dollars(low.PricePaid)} is Underpaid ({low.PercentDiff:+0.0;-0.0}%)");
        Expect(two.Verdict == Verdict.JustRight && two.PaidPerUnit == same.PaidPerUnit, "twice the price for quantity 2 is the same per-unit price");
        Expect(!same.SavedToHistory, "a guest's price check is not saved");
        Expect(same.FairLow < same.ExpectedPrice && same.ExpectedPrice < same.FairHigh, $"fair range {Dollars(same.FairLow)} to {Dollars(same.FairHigh)} surrounds the expected price");

        // The verdict must agree with the range that is shown, right at its edges, for every item.
        bool edgesOk = true;
        foreach (Item item in items)
        {
            PriceCheckResult mid = service.Check(item, service.Predict(item, 0).PredictedPrice, 1, user: null);
            // One step is a cent, or a tenth of a cent for prices under $1.
            decimal below = mid.FairLow - (mid.FairLow <= 1 ? 0.001m : 0.01m);
            decimal above = mid.FairHigh + (mid.FairHigh < 1 ? 0.001m : 0.01m);
            if (service.Check(item, mid.FairLow, 1, null).Verdict != Verdict.JustRight
                || service.Check(item, mid.FairHigh, 1, null).Verdict != Verdict.JustRight
                || service.Check(item, below, 1, null).Verdict != Verdict.Underpaid
                || service.Check(item, above, 1, null).Verdict != Verdict.Overpaid)
                edgesOk = false;
        }
        Expect(edgesOk, "for every item, the edges of the fair range are JustRight and one step past them is not");

        // ---- 4. bad input is rejected with a clear message
        Expect(Throws<ArgumentException>(() => service.Check(sample, 0, 1, null)), "a price of zero is rejected");
        Expect(Throws<ArgumentException>(() => service.Check(sample, 5, 0, null)), "a quantity of zero is rejected");
        Expect(Throws<ArgumentException>(() => service.Predict(sample, PriceService.MaxMonthsAhead + 1)), "a forecast past the limit is rejected");

        // ---- 5. search
        Expect(service.SearchItems("eggs").Any(i => i.Name.StartsWith("Eggs", StringComparison.OrdinalIgnoreCase)), "searching 'eggs' finds eggs");
        Expect(service.SearchItems("milk").Count >= 1, "searching 'milk' finds at least one item");
        Expect(service.SearchItems("zzzz").Count == 0, "searching nonsense finds nothing");
        Expect(service.FindItem(sample.Name.ToUpperInvariant())?.ItemId == sample.ItemId, "an exact name matches regardless of capitals");

        // ---- 6. the agent's tools (called directly; no model involved)
        var tools = new AgentTools(service, user: null);
        Expect(tools.CheckPrice(sample.Name, expected, 1) is PriceCheckResult, "tool CheckPrice returns a result for a known item");
        Expect(tools.CheckPrice("zzzz", 1, 1) is ToolError { Suggestions.Count: > 0 }, "tool CheckPrice returns an error with suggestions for an unknown item");
        Expect(tools.PredictPrice(sample.Name, 12) is ForecastResult, "tool PredictPrice returns a forecast");
        Expect(tools.PredictPrice(sample.Name, 999) is ToolError, "tool PredictPrice returns an error for an impossible horizon");
        Expect(tools.ListItems("") is List<ItemSummary> all && all.Count == items.Count, "tool ListItems with an empty search lists every item");
        Expect(tools.GetMyHistory() is ToolError, "tool GetMyHistory explains that a guest has no history");

        // ---- 7. the configured user's history can be read
        if (user is not null)
        {
            int logged = service.History(user).Count;
            Expect(logged >= 0, $"history for {user.Username} is readable ({logged} entries)");
        }

        Console.WriteLine();
        Console.WriteLine(failures == 0 ? "All checks passed." : $"{failures} check(s) FAILED.");
        return failures == 0;
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    private static string Dollars(decimal value) => value.ToString(value < 1 ? "$0.000" : "$0.00", English);

    private static string Clip(string text, int width) => text.Length <= width ? text : text[..(width - 1)] + "~";
}
