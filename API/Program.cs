using System.Text.Json.Serialization;
using InflationApi;
using Microsoft.Extensions.FileProviders;

// Inflation Comparison System: web API + agent.
//   dotnet run                 start the app, then open http://localhost:5080
//   dotnet run -- --selftest   check the data and the math, with no AI and no browser

bool selfTest = args.Contains("--selftest");
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args.Where(a => a != "--selftest").ToArray(),
    // Always treat the API project folder as home, so the settings files and the repo's
    // Data and UI folders are found no matter which folder the app is started from.
    ContentRootPath = FindProjectFolder()
});

// Settings come from appsettings.json. Anything private to your machine (API key,
// connection string) goes in appsettings.Local.json, which git ignores.
// Environment variables override both, e.g. Llm__ApiKey.
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false);
builder.Configuration.AddEnvironmentVariables();

var config = builder.Configuration;
string contentRoot = builder.Environment.ContentRootPath;

if (string.IsNullOrWhiteSpace(config["Urls"]))
    builder.WebHost.UseUrls("http://localhost:5080");

// JSON sent to the UI: leave out empty values, and report a malformed request as an
// error the middleware below can turn into a readable message.
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull);
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

// ---------------------------------------------------------------- 1. storage

IPriceRepository repo;
string? connectionString = NonEmpty(config["Data:SqlConnectionString"]);
if (connectionString is not null)
{
    repo = new SqlServerPriceRepository(connectionString);
}
else
{
    string? configuredCsv = NonEmpty(config["Data:PricesCsv"]);
    string? csvPath = configuredCsv ?? FindUp(contentRoot, "Data", "us_average_prices_monthly.csv");
    if (csvPath is null || !File.Exists(csvPath))
    {
        Console.Error.WriteLine(configuredCsv is null
            ? "Could not find Data/us_average_prices_monthly.csv next to the API folder. Set Data:PricesCsv to its full path."
            : $"Data:PricesCsv is set to {configuredCsv}, but there is no file there.");
        return 1;
    }
    try
    {
        repo = new CsvPriceRepository(csvPath, Path.Combine(contentRoot, "local-data", "user_prices.csv"));
    }
    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"Could not load {csvPath}: {ex.Message}");
        return 1;
    }
}

int itemCount;
try
{
    itemCount = repo.GetItems().Count;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Could not read price data from {repo.Description}: {ex.Message}");
    return 1;
}
if (itemCount == 0)
{
    Console.Error.WriteLine($"No reference items were found in {repo.Description}. For SQL Server, run Data/InflationData.SQL and then Data/load_bls_prices.SQL.");
    return 1;
}

// ---------------------------------------------------------------- 2. who is using it

// There is no login screen yet: the user comes from the Data:User setting.
// "guest" means price checks work but nothing is saved.
string username = (config["Data:User"] ?? "demo_student").Trim();
AppUser? user = null;
if (username.Length > 0 && !username.Equals("guest", StringComparison.OrdinalIgnoreCase))
{
    if (username.Equals(ReferenceData.OwnerUsername, StringComparison.OrdinalIgnoreCase))
        Console.WriteLine($"'{username}' owns the reference data and cannot be the signed-in user. Continuing as guest.");
    else if ((user = repo.FindUser(username)) is null)
        Console.WriteLine($"No account named '{username}' was found. Continuing as guest: nothing will be saved.");
}

// ---------------------------------------------------------------- 3. the app's logic and the agent

var service = new PriceService(repo);

if (selfTest)
    return SelfTest.Run(service, repo, user) ? 0 : 1;

string? apiKey = NonEmpty(config["Llm:ApiKey"]);
string? endpoint = NonEmpty(config["Llm:Endpoint"]);
string model = NonEmpty(config["Llm:Model"]) ?? "gpt-5.4-mini";

IChatAssistant assistant;
if (apiKey is null && endpoint is null)
{
    assistant = new DisabledAssistant("The assistant is off because no API key is set. Add one to API/appsettings.Local.json and restart the app.");
}
else
{
    try
    {
        assistant = new PriceAgent(new AgentTools(service, user), apiKey ?? "not-needed", model, endpoint);
    }
    catch (Exception ex)
    {
        // A bad setting (for example an Llm:Endpoint that is not a web address) should not stop the rest of the app.
        Console.WriteLine($"The assistant could not start: {ex.Message}");
        assistant = new DisabledAssistant($"The assistant could not start: {Shorten(ex.Message)} Check the Llm settings and restart the app.");
    }
}

// ---------------------------------------------------------------- 4. web server

var app = builder.Build();

// Any unhandled error under /api becomes a JSON message the UI can show.
app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (Exception ex) when (ex is not OperationCanceledException
                               && context.Request.Path.StartsWithSegments("/api") && !context.Response.HasStarted)
    {
        bool badRequest = ex is BadHttpRequestException;
        if (!badRequest) app.Logger.LogError(ex, "Request to {Path} failed", context.Request.Path);

        context.Response.StatusCode = badRequest ? 400 : 500;
        await context.Response.WriteAsJsonAsync(new
        {
            error = badRequest ? "The request was not valid." : $"The server hit an error: {Shorten(ex.Message)}"
        });
    }
});

// Serve the front end from the repo's UI folder.
string? uiIndex = FindUp(contentRoot, "UI", "index.html");
if (uiIndex is not null)
{
    var uiFiles = new PhysicalFileProvider(Path.GetDirectoryName(uiIndex)!);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = uiFiles });
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = uiFiles,
        // Always re-check with the server, so edits to the UI show up on refresh.
        OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache"
    });
}

// ---- endpoints the UI calls

app.MapGet("/api/status", () => new
{
    dataSource = repo.Description,
    dataThrough = service.DataThrough(),
    itemCount = service.SearchItems(null).Count,
    user = user is null ? null : new { user.Username, user.DisplayName },
    assistant = new { enabled = assistant.IsEnabled, status = assistant.Status },
    maxMonthsAhead = PriceService.MaxMonthsAhead
});

app.MapGet("/api/items", (string? search) =>
    service.SearchItems(search).Select(PriceService.Describe));

app.MapGet("/api/items/{itemId:guid}/series", (Guid itemId, int? monthsAhead) =>
    WithItem(itemId, item => service.Series(item, monthsAhead ?? 12)));

app.MapGet("/api/items/{itemId:guid}/forecast", (Guid itemId, int? monthsAhead) =>
    WithItem(itemId, item => service.Predict(item, monthsAhead ?? 12)));

app.MapPost("/api/check", (CheckRequest request) =>
    WithItem(request.ItemId, item => service.Check(item, request.PricePaid, request.Quantity ?? 1, user)));

app.MapGet("/api/history", () =>
    user is null ? Array.Empty<HistoryEntry>() : service.History(user));

app.MapPost("/api/chat", async (ChatRequest request, CancellationToken cancellationToken) =>
{
    if (!assistant.IsEnabled) return Fail(assistant.Status, 503);

    string message = (request.Message ?? "").Trim();
    if (message.Length == 0) return Fail("Type a question first.", 400);
    if (message.Length > 2000) return Fail("That message is too long. Keep it under 2,000 characters.", 400);

    try
    {
        string reply = await assistant.ReplyAsync(ConversationId(request), message, cancellationToken);
        return Results.Ok(new { reply });
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        return Fail("The assistant took too long to answer. Try again.", 504);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        app.Logger.LogError(ex, "The assistant failed");
        return Fail($"The assistant could not answer: {Shorten(ex.Message)}", 502);
    }
});

app.MapPost("/api/chat/reset", (ChatRequest request) =>
{
    assistant.Forget(ConversationId(request));
    return Results.Ok(new { reset = true });
});

// ---------------------------------------------------------------- 5. start

Console.WriteLine();
Console.WriteLine("Inflation Comparison System");
Console.WriteLine($"  Data:      {repo.Description}, {itemCount} items, through {service.DataThrough()}");
Console.WriteLine($"  User:      {(user is null ? "guest (nothing is saved)" : $"{user.Username} (price checks are saved)")}");
Console.WriteLine($"  Assistant: {(assistant.IsEnabled ? $"on, model {assistant.Status}" : "off")}");
Console.WriteLine($"  UI:        {(uiIndex is null ? "UI folder not found, serving the API only" : "open the address below in your browser")}");
Console.WriteLine();

app.Run();
return 0;

// ---------------------------------------------------------------- helpers

// Looks up an item, runs the action, and turns the usual problems into clear responses.
IResult WithItem(Guid itemId, Func<Item, object> action)
{
    Item? item = service.GetItem(itemId);
    if (item is null) return Fail("That item was not found. Reload the page to refresh the list.", 404);

    try { return Results.Ok(action(item)); }
    catch (ArgumentException ex) { return Fail(ex.Message, 400); }
    catch (InvalidOperationException ex) { return Fail(ex.Message, 422); }
}

static IResult Fail(string message, int statusCode) =>
    Results.Json(new { error = message }, statusCode: statusCode);

static string ConversationId(ChatRequest request)
{
    string id = (request.ConversationId ?? "").Trim();
    return id.Length is 0 or > 100 ? "default" : id;
}

static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

static string Shorten(string text) => text.Length <= 300 ? text : text[..300] + "...";

static string FindProjectFolder()
{
    foreach (string start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
    {
        for (var folder = new DirectoryInfo(start); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "InflationApi.csproj"))) return folder.FullName;
        }
    }
    return Directory.GetCurrentDirectory();
}

// Walks up from a folder until the given relative path exists. This is how the API
// finds the repo's Data and UI folders, which sit next to the API folder.
static string? FindUp(string startFolder, params string[] relativeParts)
{
    for (var folder = new DirectoryInfo(startFolder); folder is not null; folder = folder.Parent)
    {
        string candidate = Path.Combine(new[] { folder.FullName }.Concat(relativeParts).ToArray());
        if (File.Exists(candidate)) return candidate;
    }
    return null;
}
