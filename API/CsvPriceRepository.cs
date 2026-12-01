using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace InflationApi;

/// <summary>
/// Runs the app straight from the BLS CSV, with no database. Prices a user logs are
/// appended to a small local CSV file so the history survives a restart.
/// </summary>
public class CsvPriceRepository : IPriceRepository
{
    private const string UserPricesHeader = "username,item,unit,date,price";

    private readonly List<Item> _items;
    private readonly Dictionary<Guid, List<PricePoint>> _history = new();
    private readonly string _pricesFileName;
    private readonly string _userPricesFile;
    private readonly object _fileLock = new();

    public CsvPriceRepository(string pricesCsvPath, string userPricesFile)
    {
        _pricesFileName = Path.GetFileName(pricesCsvPath);
        _userPricesFile = userPricesFile;
        _items = LoadPrices(pricesCsvPath);
    }

    public string Description => $"CSV file ({_pricesFileName})";

    public IReadOnlyList<Item> GetItems() => _items;

    public IReadOnlyList<PricePoint> GetHistory(Guid itemId) =>
        _history.TryGetValue(itemId, out var points) ? points : new List<PricePoint>();

    /// <summary>There is no account table in CSV mode, so any username is accepted.</summary>
    public AppUser? FindUser(string username) =>
        string.IsNullOrWhiteSpace(username) ? null : new AppUser(StableGuid("user:" + username), username, username);

    public void SaveUserPrice(AppUser user, Item item, DateTime date, decimal pricePerUnit)
    {
        string line = string.Join(",",
            Csv.Escape(user.Username), Csv.Escape(item.Name), Csv.Escape(item.Unit),
            date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            pricePerUnit.ToString(CultureInfo.InvariantCulture));

        lock (_fileLock)
        {
            string? folder = Path.GetDirectoryName(_userPricesFile);
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

            if (!File.Exists(_userPricesFile))
                File.WriteAllText(_userPricesFile, UserPricesHeader + Environment.NewLine);
            File.AppendAllText(_userPricesFile, line + Environment.NewLine);
        }
    }

    public IReadOnlyList<UserPrice> GetUserPrices(AppUser user)
    {
        string[] lines;
        lock (_fileLock)
        {
            if (!File.Exists(_userPricesFile)) return new List<UserPrice>();
            lines = File.ReadAllLines(_userPricesFile);
        }

        // Later lines win, which gives the same "one price per item per day" rule as the database.
        var latest = new Dictionary<(string Item, DateTime Date), UserPrice>();
        foreach (string line in lines.Skip(1))
        {
            var f = Csv.ParseLine(line);
            if (f.Count < 5 || !f[0].Equals(user.Username, StringComparison.OrdinalIgnoreCase)) continue;
            if (!DateTime.TryParseExact(f[3], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) continue;
            if (!decimal.TryParse(f[4], NumberStyles.Number, CultureInfo.InvariantCulture, out var price)) continue;

            latest[(f[1], date)] = new UserPrice(f[1], f[2], date, price);
        }

        return latest.Values
            .OrderByDescending(p => p.Date)
            .ThenBy(p => p.ItemName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ---------------------------------------------------------------- loading

    private List<Item> LoadPrices(string path)
    {
        using var reader = new StreamReader(path);

        var header = Csv.ParseLine(reader.ReadLine() ?? "");
        int dateCol = Column(header, "date"), itemCol = Column(header, "item"), unitCol = Column(header, "unit"),
            categoryCol = Column(header, "category"), priceCol = Column(header, "price");

        var details = new Dictionary<string, (string Unit, string Category)>();
        var pointsByName = new Dictionary<string, List<PricePoint>>();

        int lastColumn = new[] { dateCol, itemCol, unitCol, categoryCol, priceCol }.Max();
        int skipped = 0;

        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.Trim().Length == 0) continue;
            var f = Csv.ParseLine(line);

            if (f.Count <= lastColumn
                || !DateTime.TryParseExact(f[dateCol].Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                || !decimal.TryParse(f[priceCol].Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var price)
                || price <= 0)
            {
                skipped++;
                continue;
            }

            string name = f[itemCol].Trim();
            if (!pointsByName.TryGetValue(name, out var points))
            {
                pointsByName[name] = points = new List<PricePoint>();
                details[name] = (f[unitCol].Trim(), ReferenceData.MapCategory(f[categoryCol], name));
            }
            points.Add(new PricePoint(new DateTime(date.Year, date.Month, 1), price));
        }

        if (pointsByName.Count == 0)
            throw new InvalidDataException(
                $"No price rows could be read from {_pricesFileName}. Dates must look like 2026-07-01 and prices like 4.313.");
        if (skipped > 0)
            Console.WriteLine($"Note: skipped {skipped} row(s) in {_pricesFileName} that had no readable date or price.");

        var items = new List<Item>();
        foreach (var (name, unsorted) in pointsByName)
        {
            // Oldest first, one point per month (if a month appears twice, the later row wins).
            var points = new List<PricePoint>();
            foreach (PricePoint point in unsorted.OrderBy(p => p.Period))
            {
                if (points.Count > 0 && points[^1].Period == point.Period) points[^1] = point;
                else points.Add(point);
            }

            Guid id = StableGuid("item:" + name);
            _history[id] = points;
            items.Add(new Item(id, name, details[name].Category, details[name].Unit, points[^1].Period, points[^1].Price));
        }

        return ReferenceData.CurrentOnly(items);
    }

    private static int Column(List<string> header, string name)
    {
        int index = header.FindIndex(h => h.Trim().Equals(name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 ? index : throw new InvalidDataException($"The prices CSV has no '{name}' column.");
    }

    /// <summary>The same name always gets the same id, so ids survive a restart.</summary>
    private static Guid StableGuid(string text) => new(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 16));
}

/// <summary>Just enough CSV handling for these files: quoted fields and doubled quotes.</summary>
public static class Csv
{
    public static List<string> ParseLine(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        bool quoted = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else current.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { fields.Add(current.ToString()); current.Clear(); }
            else current.Append(c);
        }

        fields.Add(current.ToString());
        return fields;
    }

    public static string Escape(string field) =>
        field.IndexOfAny(new[] { ',', '"', '\n', '\r' }) < 0 ? field : "\"" + field.Replace("\"", "\"\"") + "\"";
}
