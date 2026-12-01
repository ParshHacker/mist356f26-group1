namespace InflationApi;

/// <summary>
/// The chat side of the app. PriceAgent is the real one; DisabledAssistant stands in
/// when no model is configured, so everything else still works without an API key.
/// </summary>
public interface IChatAssistant
{
    bool IsEnabled { get; }

    /// <summary>The model name when enabled, or why the assistant is off.</summary>
    string Status { get; }

    /// <summary>Answers one message. Messages with the same conversationId share context.</summary>
    Task<string> ReplyAsync(string conversationId, string message, CancellationToken cancellationToken);

    /// <summary>Drops a conversation so the next message starts fresh.</summary>
    void Forget(string conversationId);
}

public sealed class DisabledAssistant(string reason) : IChatAssistant
{
    public bool IsEnabled => false;
    public string Status => reason;

    public Task<string> ReplyAsync(string conversationId, string message, CancellationToken cancellationToken) =>
        Task.FromResult(reason);

    public void Forget(string conversationId) { }
}
