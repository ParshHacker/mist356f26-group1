using System.Data;
using Microsoft.Data.SqlClient;

namespace InflationApi;

/// <summary>
/// Reads and writes the tables created by Data/InflationData.SQL.
///
/// How the tables are used:
///   BLS reference data  = ITEM rows owned by the "bls_reference" account, with their
///                         monthly prices in ITEMPRICE (loaded by Data/load_bls_prices.SQL).
///   A user's history    = the user's own ITEM rows (same Name as the reference item),
///                         with one ITEMPRICE row per day they logged a price.
/// So a logged price lands in the same tables that baskets and reports are built on.
/// </summary>
public class SqlServerPriceRepository(string connectionString) : IPriceRepository
{
    public string Description => "SQL Server";

    public IReadOnlyList<Item> GetItems()
    {
        // Each reference item together with its newest price.
        const string sql = """
            select i.ItemID, i.Name, i.Category, i.UnitOfMeasurement, p.PriceDate, p.Price
            from ITEM i
            join APPUSER u on u.UserID = i.UserID
            join ITEMPRICE p on p.ItemID = i.ItemID
            where u.Username = @owner
              and p.PriceDate = (select max(p2.PriceDate) from ITEMPRICE p2 where p2.ItemID = i.ItemID)
            """;

        using var conn = Open();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@owner", ReferenceData.OwnerUsername);

        var items = new List<Item>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            items.Add(new Item(reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                               reader.GetString(3), reader.GetDateTime(4), reader.GetDecimal(5)));
        }
        return ReferenceData.CurrentOnly(items);
    }

    public IReadOnlyList<PricePoint> GetHistory(Guid itemId)
    {
        const string sql = "select PriceDate, Price from ITEMPRICE where ItemID = @item order by PriceDate";

        using var conn = Open();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@item", itemId);

        var points = new List<PricePoint>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            DateTime date = reader.GetDateTime(0);
            var point = new PricePoint(new DateTime(date.Year, date.Month, 1), reader.GetDecimal(1));

            // The engine expects one point per month; if a month has several, keep the latest.
            if (points.Count > 0 && points[^1].Period == point.Period) points[^1] = point;
            else points.Add(point);
        }
        return points;
    }

    public AppUser? FindUser(string username)
    {
        const string sql = "select UserID, Username, FirstName from APPUSER where Username = @name";

        using var conn = Open();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@name", username);

        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new AppUser(reader.GetGuid(0), reader.GetString(1), reader.GetString(2)) : null;
    }

    public void SaveUserPrice(AppUser user, Item item, DateTime date, decimal pricePerUnit)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();

        // 1. Find the user's own copy of the item, or create it.
        Guid? ownItemId;
        using (var find = new SqlCommand("select ItemID from ITEM where UserID = @user and Name = @name", conn, tx))
        {
            find.Parameters.AddWithValue("@user", user.UserId);
            find.Parameters.AddWithValue("@name", item.Name);
            ownItemId = find.ExecuteScalar() as Guid?;
        }

        if (ownItemId is null)
        {
            ownItemId = Guid.NewGuid();
            using var create = new SqlCommand("""
                insert into ITEM (ItemID, UserID, Name, Category, UnitOfMeasurement)
                values (@id, @user, @name, @category, @unit)
                """, conn, tx);
            create.Parameters.AddWithValue("@id", ownItemId.Value);
            create.Parameters.AddWithValue("@user", user.UserId);
            create.Parameters.AddWithValue("@name", item.Name);
            create.Parameters.AddWithValue("@category", item.Category);
            create.Parameters.AddWithValue("@unit", item.Unit);
            create.ExecuteNonQuery();
        }

        // 2. ITEMPRICE allows one price per item per day: update today's row if it exists, else insert.
        int updated;
        using (var update = new SqlCommand("update ITEMPRICE set Price = @price where ItemID = @id and PriceDate = @date", conn, tx))
        {
            update.Parameters.AddWithValue("@price", pricePerUnit);
            update.Parameters.AddWithValue("@id", ownItemId.Value);
            update.Parameters.Add("@date", SqlDbType.Date).Value = date.Date;
            updated = update.ExecuteNonQuery();
        }

        if (updated == 0)
        {
            using var insert = new SqlCommand("insert into ITEMPRICE (ItemID, PriceDate, Price) values (@id, @date, @price)", conn, tx);
            insert.Parameters.AddWithValue("@id", ownItemId.Value);
            insert.Parameters.Add("@date", SqlDbType.Date).Value = date.Date;
            insert.Parameters.AddWithValue("@price", pricePerUnit);
            insert.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public IReadOnlyList<UserPrice> GetUserPrices(AppUser user)
    {
        const string sql = """
            select i.Name, i.UnitOfMeasurement, p.PriceDate, p.Price
            from ITEMPRICE p
            join ITEM i on i.ItemID = p.ItemID
            where i.UserID = @user
            order by p.PriceDate desc, i.Name
            """;

        using var conn = Open();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@user", user.UserId);

        var prices = new List<UserPrice>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            prices.Add(new UserPrice(reader.GetString(0), reader.GetString(1), reader.GetDateTime(2), reader.GetDecimal(3)));
        return prices;
    }

    private SqlConnection Open()
    {
        var conn = new SqlConnection(connectionString);
        conn.Open();
        return conn;
    }
}
