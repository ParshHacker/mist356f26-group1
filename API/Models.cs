using System.Text.Json.Serialization;

namespace InflationApi;

// ---------------------------------------------------------------- core data

/// <summary>Was the price above, inside, or below the fair range?</summary>
[JsonConverter(typeof(JsonStringEnumConverter<Verdict>))]
public enum Verdict { Underpaid, JustRight, Overpaid }

/// <summary>A reference item with BLS price data. LastPeriod/LastPrice are its newest data point.</summary>
public record Item(Guid ItemId, string Name, string Category, string Unit, DateTime LastPeriod, decimal LastPrice);

/// <summary>The average price of an item in one month. Period is the first day of that month.</summary>
public record PricePoint(DateTime Period, decimal Price);

public record AppUser(Guid UserId, string Username, string DisplayName);

/// <summary>One price a user logged: what they paid per unit of an item on a date.</summary>
public record UserPrice(string ItemName, string Unit, DateTime Date, decimal PricePerUnit);

/// <summary>
/// What an item is expected to cost in a given month, already rounded the way it is shown.
/// Low and High are the edges of the fair range: a price from Low to High, edges included,
/// is "just right". BandPercent is how wide that range is (5 means plus or minus 5%).
/// IsActual = the BLS average for that month exists; otherwise the price is a forecast.
/// </summary>
public record Estimate(decimal Price, decimal Low, decimal High, decimal BandPercent,
                       bool IsActual, DateTime DataThrough, int MonthsPastData);

// ---------------------------------------------------------------- results
// These are returned by PriceService. The web API sends them to the UI as JSON,
// and the agent's tools hand the same objects to the model.

public record ItemInfo(Guid ItemId, string Name, string Category, string Unit,
                       decimal LatestPrice, string LatestMonth);

public record PriceCheckResult(
    string Item, string Unit, string Date,
    decimal PricePaid, decimal Quantity, decimal PaidPerUnit,
    decimal ExpectedPrice, decimal FairLow, decimal FairHigh, decimal FairRangePercent,
    decimal PercentDiff, Verdict Verdict,
    bool IsEstimate, string EstimateFor, string DataThrough,
    bool SavedToHistory);

public record ForecastResult(
    string Item, string Unit, int MonthsAhead, string ForMonth,
    decimal ExpectedNow, decimal PredictedPrice, decimal ChangePercent,
    decimal LowEstimate, decimal HighEstimate, decimal TypicalErrorPercent,
    string DataThrough);

public record HistoryEntry(
    string Item, string Unit, string Date, decimal PaidPerUnit,
    decimal? ExpectedPrice, decimal? PercentDiff, Verdict? Verdict);

/// <summary>Everything the price chart needs for one item.</summary>
public record SeriesResult(
    string Item, string Unit, string DataThrough, string CurrentMonth,
    IReadOnlyList<SeriesPoint> History, IReadOnlyList<SeriesPoint> Forecast);

/// <summary>Month is "yyyy-MM". Low/High are only set on forecast points.</summary>
public record SeriesPoint(string Month, decimal Price, decimal? Low = null, decimal? High = null);

// ---------------------------------------------------------------- requests from the UI

public record CheckRequest(Guid ItemId, decimal PricePaid, decimal? Quantity);

public record ChatRequest(string? ConversationId, string? Message);
