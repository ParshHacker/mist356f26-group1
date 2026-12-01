namespace InflationApi;

/// <summary>
/// All of the math, and nothing else: no database, no AI. The same inputs always give
/// the same outputs, so every number the app shows can be re-derived and explained.
///
/// Expected price for a month:
///   1. If BLS has published that month, use the published average.
///   2. Otherwise forecast it: start from the latest published price, then add half of
///      the item's 5-year monthly trend for each month past the data. (Half, because
///      replaying 11 years of this data showed the full trend overshoots. See README.)
///
/// Fair range around a forecast:
///   Replay the same forecast on the item's own past ("what would we have predicted
///   N months out, and how far off were we?") and take the error that 3 out of 4 of
///   those replays stayed within. Steady items get a tight range, jumpy ones a wide one.
/// </summary>
public static class PriceEngine
{
    /// <summary>Fair range when the month's actual BLS average is known: plus or minus 5%.</summary>
    public const double BaseBandPercent = 5;

    /// <summary>
    /// Fair range for an item with too little history to measure its own error at this
    /// distance. It borrows what the other items typically show: across the 64 current
    /// items the measured range is about 6% at 5 months, 9% at 12, 14% at 24 and 26% at
    /// 48, and this line sits just above those, with a floor of 15%.
    /// </summary>
    private static double FallbackBandPercent(int monthsPast) => Math.Max(15, 4 + 0.5 * monthsPast);

    private const int TrendMonths = 60;        // the trend is fitted over this many months
    private const double TrendDamping = 0.5;   // share of the trend that is carried forward
    private const int MinTrendPoints = 12;     // fewer data points than this: no trend, level only
    private const int MinBacktestHistory = 12; // a replay needs at least this much data before it
    private const int MinBacktestSamples = 12; // fewer replays than this: error is "unknown"
    private const double BandQuantile = 0.75;  // "3 out of 4 replays were within this error"

    /// <summary>Months since year 0, so that two dates can be subtracted as whole months.</summary>
    public static int MonthIndex(DateTime date) => date.Year * 12 + date.Month - 1;

    public static DateTime MonthStart(int monthIndex) => new(monthIndex / 12, monthIndex % 12 + 1, 1);

    /// <summary>
    /// Expected price of an item in the month of <paramref name="date"/>.
    /// <paramref name="history"/> must be sorted oldest first, one point per month.
    /// </summary>
    public static Estimate EstimateAt(IReadOnlyList<PricePoint> history, DateTime date)
    {
        int target = MonthIndex(date);

        // Only data from the target month or earlier may be used.
        int count = 0;
        while (count < history.Count && MonthIndex(history[count].Period) <= target) count++;
        if (count == 0)
            throw new InvalidOperationException("There is no price data on or before that date.");

        PricePoint last = history[count - 1];
        int monthsPast = target - MonthIndex(last.Period);

        if (monthsPast == 0)
            return Build(last.Price, BaseBandPercent, isActual: true, last.Period, 0);

        double price = Forecast(history, count, target);
        double band = Math.Max(BaseBandPercent, TypicalErrorPercent(history, count, monthsPast) ?? FallbackBandPercent(monthsPast));

        return Build((decimal)Math.Round(price, 4), band, isActual: false, last.Period, monthsPast);
    }

    /// <summary>
    /// Compares a price paid (per unit) with an estimate. The verdict is decided against
    /// the rounded dollar range, the same numbers the user sees, so a price shown as
    /// inside the range is never called over or under.
    /// </summary>
    public static (Verdict Verdict, decimal PercentDiff) Judge(decimal paidPerUnit, Estimate estimate)
    {
        Verdict verdict =
            paidPerUnit > estimate.High ? Verdict.Overpaid :
            paidPerUnit < estimate.Low ? Verdict.Underpaid :
            Verdict.JustRight;

        decimal diff = estimate.Price <= 0 ? 0 : (paidPerUnit - estimate.Price) / estimate.Price * 100;
        return (verdict, Math.Round(diff, 1));
    }

    /// <summary>Dollars as people read them: cents normally, tenths of a cent under $1.</summary>
    public static decimal Money(decimal value) =>
        Math.Round(value, value < 1 ? 3 : 2, MidpointRounding.AwayFromZero);

    /// <summary>Rounds once, here, so every later step works from the numbers that are displayed.</summary>
    private static Estimate Build(decimal rawPrice, double bandPercent, bool isActual, DateTime dataThrough, int monthsPast)
    {
        decimal price = Money(rawPrice);
        decimal band = (decimal)Math.Round(bandPercent, 1);
        return new Estimate(price, Money(price * (1 - band / 100)), Money(price * (1 + band / 100)), band,
                            isActual, dataThrough, monthsPast);
    }

    /// <summary>
    /// Forecast for <paramref name="targetMonth"/> using only the first
    /// <paramref name="count"/> points (that limit is what lets us replay the past).
    /// </summary>
    private static double Forecast(IReadOnlyList<PricePoint> points, int count, int targetMonth)
    {
        PricePoint last = points[count - 1];
        int lastMonth = MonthIndex(last.Period);

        // Least-squares line through the last 5 years of prices; only its slope is used.
        double sx = 0, sy = 0, sxx = 0, sxy = 0;
        int n = 0;
        for (int i = count - 1; i >= 0; i--)
        {
            int month = MonthIndex(points[i].Period);
            if (month <= lastMonth - TrendMonths) break;

            double x = month - lastMonth;        // 0 for the newest month, negative going back
            double y = (double)points[i].Price;
            sx += x; sy += y; sxx += x * x; sxy += x * y; n++;
        }

        double slope = 0;                        // dollars per month
        if (n >= MinTrendPoints)
        {
            double denominator = n * sxx - sx * sx;
            if (denominator != 0) slope = (n * sxy - sx * sy) / denominator;
        }

        return Math.Max(0, (double)last.Price + TrendDamping * slope * (targetMonth - lastMonth));
    }

    /// <summary>
    /// How far off this forecast has typically been for this item, <paramref name="monthsPast"/>
    /// months beyond the data, as a percentage. Null when there is too little history to tell.
    /// </summary>
    private static double? TypicalErrorPercent(IReadOnlyList<PricePoint> points, int count, int monthsPast)
    {
        var priceByMonth = new Dictionary<int, double>(count);
        for (int i = 0; i < count; i++)
            priceByMonth[MonthIndex(points[i].Period)] = (double)points[i].Price;

        var errors = new List<double>();
        for (int cut = MinBacktestHistory; cut < count; cut++)
        {
            // Pretend the data ended at points[cut - 1] and forecast the same distance ahead.
            int target = MonthIndex(points[cut - 1].Period) + monthsPast;
            if (!priceByMonth.TryGetValue(target, out double actual) || actual <= 0) continue;

            errors.Add(Math.Abs(Forecast(points, cut, target) - actual) / actual * 100);
        }

        if (errors.Count < MinBacktestSamples) return null;

        errors.Sort();
        return errors[Math.Min(errors.Count - 1, (int)(errors.Count * BandQuantile))];
    }
}
