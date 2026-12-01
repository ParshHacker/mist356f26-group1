# Inflation Comparison System (mist356f26-group1)

A web app for checking everyday prices against the U.S. average. You pick an item and
say what you paid; it tells you whether that was over, under, or just right, shows the
price trend with a forecast, and keeps a history of what you logged. An AI assistant
sits alongside and does the same things through chat.

## Quick start

You need the .NET SDK, version 8 or newer (`dotnet --version` shows what you have).
The first run downloads two NuGet packages, so it needs an internet connection. If the
download complains on an older SDK, install the current .NET SDK and try again.

```
cd API
dotnet run -- --selftest
dotnet run
```

The first command checks the data and the math and prints a pass/fail list. It uses no
AI and no browser, so get it passing before anything else. The second starts the app;
open http://localhost:5080.

Out of the box the app reads the BLS file in `Data/` (no database needed), saves price
checks for a sample user called `demo_student`, and runs with the assistant switched
off. The two sections below turn on the assistant and SQL Server.

## What is in the repo

| Path | What it is |
|---|---|
| `API/` | The C# backend: price math, storage, the agent, and the web endpoints |
| `UI/` | The browser front end (plain HTML, CSS, and JavaScript; no build step) |
| `UI/fonts/` | The Archivo typeface, bundled so the page works offline (SIL Open Font License, included) |
| `Data/InflationData.SQL` | The team's table definitions, with one change (see "Changes to existing files") |
| `Data/load_bls_prices.SQL` | Loads the BLS prices into the tables. Generated; do not edit by hand |
| `Data/make_load_script.py` | Rebuilds `load_bls_prices.SQL` from the CSV |
| `Data/us_average_prices_monthly.csv` | The BLS data the app uses. The other two CSVs are not read by the app |

Inside `API/`:

| File | Job |
|---|---|
| `Program.cs` | Reads settings, wires everything together, defines the web endpoints |
| `PriceEngine.cs` | All of the math: expected price, forecast, fair range, verdict |
| `PriceService.cs` | What the app can do: search items, check a price, forecast, history |
| `IPriceRepository.cs` | What the app needs from storage |
| `CsvPriceRepository.cs` | Storage version 1: the CSV file, plus a small local file for history |
| `SqlServerPriceRepository.cs` | Storage version 2: the SQL Server tables |
| `AgentTools.cs` | The four things the agent is allowed to do |
| `PriceAgent.cs` | The agent itself (instructions, model connection, conversations) |
| `IChatAssistant.cs` | Lets the app run with the assistant on or off |
| `SelfTest.cs` | The `--selftest` checks |
| `Models.cs` | The data shapes passed between the pieces |

## Turn on the assistant

1. Copy `API/appsettings.Local.example.json` to `API/appsettings.Local.json`. Git ignores
   that file, so your key stays off GitHub.
2. Paste your API key into `Llm:ApiKey`.
3. Restart the app. The startup lines should say `Assistant: on`.

The default model is `gpt-5.4-mini`. Change `Llm:Model` to use another one. To use a
different service that speaks the OpenAI API, including a model running on your own
machine, set `Llm:Endpoint` to its address. The model must support tool calling.

## Use SQL Server instead of the CSV

1. In your database, run `Data/InflationData.SQL`. It drops and recreates the tables.
2. Run `Data/load_bls_prices.SQL`. It finishes by showing 74 items and 8,869 prices.
3. Put your connection string in `API/appsettings.Local.json` under
   `Data:SqlConnectionString`, for example:

   ```json
   {
     "Data": {
       "SqlConnectionString": "Server=localhost;Database=YourDatabase;Trusted_Connection=True;TrustServerCertificate=True;"
     }
   }
   ```

   For a SQL login, replace `Trusted_Connection=True` with `User Id=...;Password=...`.
   `TrustServerCertificate=True` is needed for most local servers because the driver
   encrypts by default.
4. Restart the app. The startup lines should say `Data: SQL Server`.

How the tables are used:

- **BLS reference data** is a set of `ITEM` rows owned by an account named
  `bls_reference`, with monthly prices in `ITEMPRICE`. `ITEM.UserID` is required, so
  shared items need an owner; the load script creates that account.
- **A user's history** is the user's own `ITEM` row (same name as the reference item)
  with one `ITEMPRICE` row per day they logged a price. No new table was needed, and
  logged prices land where baskets and reports can use them.
- `ITEMPRICE` allows one price per item per day, so checking the same item twice in a
  day keeps the second price.

When BLS data is refreshed: replace the CSV, run `python Data/make_load_script.py`,
then run `load_bls_prices.SQL` again. It only adds and corrects; it never duplicates.

## How the numbers are worked out

Everything here is plain C# in `PriceEngine.cs`. The AI does none of it.

**Expected price.** If BLS has published the month in question, the expected price is
that published average. BLS runs a few months behind, so for today the app usually has
to estimate: it starts from the latest published price and adds half of the item's
5-year trend for each month past the data.

**Why half the trend.** The choice was tested by replaying the 11 years of data in the
CSV: stand at a past month, forecast ahead, compare with what happened. Across the 64
current items, carrying the full trend forward was the least accurate of the options at
every distance tested. Carrying no trend was as accurate, but it ran low, because prices
do drift up. Half the trend matched the best accuracy and stayed within about 1% of
unbiased over the last three years of data.

| Months past the data | Typical miss | Average miss |
|---:|---:|---:|
| 1 | 1.5% | 2.3% |
| 5 | 3.5% | 5.7% |
| 12 | 5.5% | 8.0% |
| 24 | 9.5% | 11.7% |
| 48 | 19.7% | 19.7% |

The practical reading: the best single guess for next year's price is close to this
year's price, so forecasts move slowly. The range around a forecast tells you more than
the forecast itself.

**Fair range.** When the month is published, fair means within 5% of the average. When
the price is an estimate, the app replays the same forecast on that one item's history
and takes the miss that 3 out of 4 replays stayed within, with 5% as the floor. Steady
items get a tight range (milk is about 6% five months out); jumpy ones get a wide one
(eggs are about 32%). Tested five months out on months the rule had not seen, the true
average landed inside the range 76% of the time, which is what "3 out of 4" promises.
An item with too little history to replay a given distance borrows a range slightly
wider than the other items typically show at that distance.

**Verdict.** Above the fair range is Overpaid, below it is Underpaid, inside it is
Just right. The expected price and the range are rounded once, the way they are shown,
and the verdict is decided against those rounded numbers. A price that is displayed as
inside the range is never called over or under.

## How the agent fits in

```
You type a question in the chat panel
  -> the model reads it and picks a tool            (PriceAgent.cs: instructions)
  -> the tool runs ordinary C#                      (AgentTools.cs -> PriceService.cs)
  -> the result goes back to the model as JSON
  -> the model writes the reply from those numbers
```

The form on the page and the agent call the same `PriceService` methods, so they
always agree. The agent has four tools: `ListItems`, `CheckPrice`, `PredictPrice`, and
`GetMyHistory`. `CheckPrice` saves the price for a signed-in user, the same as the form.

## Settings

Defaults live in `API/appsettings.json`. Put anything private or specific to your
machine in `API/appsettings.Local.json`. Environment variables override both; use two
underscores for the colon, for example `Llm__ApiKey`.

| Setting | Default | Meaning |
|---|---|---|
| `Urls` | `http://localhost:5080` | Where the app listens |
| `Data:SqlConnectionString` | empty | Empty means use the CSV file |
| `Data:PricesCsv` | empty | Empty means find `Data/us_average_prices_monthly.csv` automatically |
| `Data:User` | `demo_student` | Whose history is saved. `guest` saves nothing |
| `Llm:ApiKey` | empty | Empty means the assistant is off |
| `Llm:Model` | `gpt-5.4-mini` | Which model to ask |
| `Llm:Endpoint` | empty | Empty means OpenAI. Set it for another compatible service |

## Changes to existing files

- `Data/InflationData.SQL`: `ITEMPRICE.Price` went from `DECIMAL(10,2)` to
  `DECIMAL(10,3)`. BLS publishes to a tenth of a cent, and rounding an item like
  electricity ($0.197 per KWH) to two places shifts it by 1.5%.
- `Data/load_bls_prices.SQL` was empty and is now the generated loader.
- `README.md` is this file.
- `API/CreateA` and `UI/CreateU` are untouched. They look like placeholders and can be
  deleted now that both folders have real files.

## Limits worth knowing

- **No sign-in yet.** The user comes from the `Data:User` setting. `APPUSER` has a
  password column, and the two accounts the load script creates hold a placeholder in
  it. When you build sign-in, store a salted hash there, never the password.
- **National averages.** BLS prices are U.S. city averages. A real store in a real town
  can sit well above or below them.
- **No seasons.** The forecast does not model seasonal swings, which is why strawberries
  and oranges have the widest ranges. Adding it helped those two a lot and most other
  items not at all, so it was left out.
- **Item coverage.** The data has 74 BLS items; 10 are discontinued and hidden, leaving
  64. They are groceries, fuel, and utilities. There is no apparel, so a suit cannot be
  checked yet.
- **Categories in the CSV.** A few items carry odd categories (coffee is under "Beef",
  potato chips under "Vegetables"). The app is not affected, because it maps everything
  onto the eight CPI groups the `ITEM` table allows, but the CSV may be worth fixing at
  its source.
- **Baskets and reports** (`BASKET`, `INFLATIONCALCULATOR`, `REPORT`) are not used by
  the app yet.

## What was tested, and what was not

Tested:

- All C# compiles with zero warnings on .NET SDK 8.0 and 10.0, using stand-ins for the
  two NuGet packages (see below).
- The self-test passes on the real CSV on both. It includes, for every item, a check
  that the edges of the fair range are judged Just right and one step past them is not.
- Every forecast value the API serves (64 items, every month out to 48 months ahead)
  matches a second, independent implementation of the same method written in Python.
- Every web endpoint, including error cases.
- The UI in Chrome: every one of the 64 items at desktop and phone widths, light and
  dark mode, mouse and keyboard only, plus an automated accessibility scan (axe-core)
  with no violations. Firefox and Safari were not tried.
- Both SQL scripts, and every SQL statement in `SqlServerPriceRepository.cs`, parse
  cleanly with Microsoft's own T-SQL parser.
- The SQL logic was run against a stand-in database built from `InflationData.SQL`
  itself: the load, a repeat load, and a repair of a changed and a deleted row. Through
  the app, CSV storage and SQL storage gave identical answers for every item.

Not tested, because the environment this was built in could not reach them:

- **A real SQL Server.** The stand-in was SQLite, which checks the logic but not
  SQL Server's own behavior.
- **The real NuGet packages.** The agent code was compiled against stand-ins that copy
  the method signatures from the libraries' published source at the pinned versions
  (`Microsoft.Agents.AI.OpenAI` 1.28.0, `Microsoft.Data.SqlClient` 6.1.6).
- **A real model.** The chat panel, conversations, tool calls, and error handling were
  exercised with a scripted stand-in. How well a model chooses tools and words its
  answers has not been seen yet.

If the first `dotnet run` reports a compile error, it will most likely be in
`PriceAgent.cs` or `SqlServerPriceRepository.cs`, the two files that touch those packages.
