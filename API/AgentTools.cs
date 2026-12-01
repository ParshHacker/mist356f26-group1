using System.ComponentModel;

namespace InflationApi;

/// <summary>
/// The four things the agent is allowed to do. Each method is a thin wrapper around
/// PriceService: the agent decides WHICH tool to call and with what arguments, and the
/// C# code does the actual work. The agent never does arithmetic of its own.
///
/// The [Description] text is what the model reads when choosing a tool, so keep it
/// accurate if you change what a method does.
///
/// Tools never throw. On a problem they return a ToolError so the agent can tell the
/// user what went wrong.
/// </summary>
public class AgentTools(PriceService service, AppUser? user)
{
    [Description("Find items that have BLS price data. Returns each item's exact name, unit, and latest average price. Call this first to get the exact item name the other tools need.")]
    public object ListItems(
        [Description("A keyword such as 'milk', 'eggs' or 'gasoline'. Use an empty string to list every item.")] string search)
    {
        var matches = service.SearchItems(search);
        if (matches.Count == 0)
            return new ToolError($"No item matches '{search}'.", AllItemNames());

        return matches.Select(i => new ItemSummary(i.Name, i.Unit, PriceService.Money(i.LastPrice))).ToList();
    }

    [Description("Judge a price the user paid today: over, under, or just right compared with the expected price. If the user is signed in, this also saves the price to their history.")]
    public object CheckPrice(
        [Description("Exact item name from ListItems, for example 'Milk, fresh, whole, fortified'.")] string item,
        [Description("Total amount the user paid, in US dollars.")] decimal pricePaid,
        [Description("How many of the item's listed unit that amount bought. 2 gallons of milk is 2. Use 1 when they bought exactly one unit.")] decimal quantity)
    {
        Item? found = service.FindItem(item);
        if (found is null) return UnknownItem(item);

        try { return service.Check(found, pricePaid, quantity, user); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return new ToolError(ex.Message); }
    }

    [Description("Forecast what an item is expected to cost a number of months from now, with a low and high estimate.")]
    public object PredictPrice(
        [Description("Exact item name from ListItems.")] string item,
        [Description("How many months from now, from 0 to 48. Use 0 for the expected price today.")] int monthsAhead)
    {
        Item? found = service.FindItem(item);
        if (found is null) return UnknownItem(item);

        try { return service.Predict(found, monthsAhead); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return new ToolError(ex.Message); }
    }

    [Description("Get the prices the signed-in user has logged before, newest first, each with its verdict.")]
    public object GetMyHistory()
    {
        if (user is null)
            return new ToolError("Nobody is signed in, so no history is being saved. Price checks still work.");

        var entries = service.History(user, limit: 25);
        return entries.Count == 0 ? new ToolError("This user has not logged any prices yet.") : entries;
    }

    // ---------------------------------------------------------------- helpers

    private ToolError UnknownItem(string text)
    {
        var close = service.SearchItems(text).Select(i => i.Name).ToList();
        return close.Count > 0
            ? new ToolError($"'{text}' matches more than one item. Pick one of the suggestions.", close)
            : new ToolError($"No item matches '{text}'.", AllItemNames());
    }

    private List<string> AllItemNames() => service.SearchItems(null).Select(i => i.Name).ToList();
}

/// <summary>One row of ListItems output.</summary>
public record ItemSummary(string Name, string Unit, decimal LatestPrice);

/// <summary>What a tool returns instead of a result when something went wrong.</summary>
public record ToolError(string Error, IReadOnlyList<string>? Suggestions = null);
