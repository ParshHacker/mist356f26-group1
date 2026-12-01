using System.ClientModel;
using System.Collections.Concurrent;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;

namespace InflationApi;

/// <summary>
/// The AI agent. This is the only file that uses the Microsoft Agent Framework, so if a
/// package update ever renames something, the fix is in here.
///
/// The agent gets a set of instructions and the four tools in AgentTools. For each user
/// message the model decides which tools to call; the framework runs them and feeds the
/// results back until the model has an answer.
/// </summary>
public sealed class PriceAgent : IChatAssistant
{
    private const int MaxConversations = 200;
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(90);

    private const string Instructions = """
        You are the assistant built into the Inflation Comparison System, a class project
        that helps college students judge everyday prices against U.S. average prices
        published by the Bureau of Labor Statistics (BLS).

        Your tools:
        - ListItems: find which items have data, and their exact names and units.
        - CheckPrice: say whether a price the user paid was over, under, or just right.
        - PredictPrice: estimate what an item will cost up to 48 months from now.
        - GetMyHistory: show the prices the user has logged before.

        Rules:
        1. Numbers come from tools only. Every dollar amount, percentage, and verdict you
           state must appear in a tool result from this conversation. Do not estimate or do
           arithmetic yourself. The one exception is a simple unit conversion the user
           needs (16 oz = 1 lb, 12 = 1 dozen, 128 fl oz = 1 gallon); say the conversion
           out loud when you use one.
        2. The tools need exact item names. Call ListItems with a keyword first unless the
           exact name is already in this conversation. If several items fit (for example
           whole milk and low-fat milk), ask the user which one they mean.
        3. Prices are per the item's unit, which every result shows. If the user bought a
           different amount, pass it as quantity. If you cannot tell the amount, ask.
        4. If the user did not give a price, ask for it. Never guess one.
        5. Call CheckPrice once per purchase. When savedToHistory is true, mention briefly
           that the price was saved.
        6. Verdicts: JustRight is inside the fair range, Overpaid is above it, Underpaid is
           below it (a good deal). When isEstimate is true the expected price is a
           forecast, because BLS data only runs through the month in dataThrough. Say so
           in a few words.
        7. Forecasts are estimates. Give the predicted price together with its low and high
           estimate, and never present it as certain.
        8. If a tool returns an error, tell the user plainly what went wrong and what they
           can do next, such as naming a few items that are available.
        9. These are U.S. city averages and local stores differ. Mention that only when it
           helps explain a result.
        10. Stay on prices, inflation, and student budgeting. Politely decline anything else.

        Style: plain text only. No Markdown, no bullet symbols, no headings. Lead with the
        answer (the verdict or the number), then one or two short sentences of explanation.
        Write dollar amounts like $4.29.
        """;

    private readonly AIAgent _agent;
    private readonly ConcurrentDictionary<string, AgentSession> _sessions = new();

    /// <param name="endpoint">
    /// Leave empty for OpenAI. Set it to use another OpenAI-compatible service,
    /// for example a model running on your own machine.
    /// </param>
    public PriceAgent(AgentTools tools, string apiKey, string model, string? endpoint)
    {
        var options = new OpenAIClientOptions();
        if (!string.IsNullOrWhiteSpace(endpoint)) options.Endpoint = new Uri(endpoint);

        ChatClient chatClient = new OpenAIClient(new ApiKeyCredential(apiKey), options).GetChatClient(model);

        _agent = chatClient.AsAIAgent(
            instructions: Instructions,
            name: "PriceAssistant",
            tools:
            [
                AIFunctionFactory.Create(tools.ListItems),
                AIFunctionFactory.Create(tools.CheckPrice),
                AIFunctionFactory.Create(tools.PredictPrice),
                AIFunctionFactory.Create(tools.GetMyHistory),
            ]);

        Status = model;
    }

    public bool IsEnabled => true;

    public string Status { get; }

    public async Task<string> ReplyAsync(string conversationId, string message, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReplyTimeout);

        // A session holds the conversation so far, so follow-ups like "and next year?" work.
        if (!_sessions.TryGetValue(conversationId, out AgentSession? session))
        {
            if (_sessions.Count >= MaxConversations) _sessions.Clear();
            session = await _agent.CreateSessionAsync(timeout.Token);
            _sessions[conversationId] = session;
        }

        AgentResponse response = await _agent.RunAsync(message, session, cancellationToken: timeout.Token);
        return response.Text;
    }

    public void Forget(string conversationId) => _sessions.TryRemove(conversationId, out _);
}
