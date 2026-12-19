using Microsoft.Extensions.AI;

namespace Almsora.LlmKit;

/// <summary>Price in USD per one million tokens.</summary>
public sealed record ModelPrice(decimal InputPerMillion, decimal OutputPerMillion);

/// <summary>Thrown when the configured budget has been reached.</summary>
public sealed class BudgetExceededException : Exception
{
    public decimal Limit { get; }
    public decimal Spent { get; }

    public BudgetExceededException(decimal limit, decimal spent)
        : base($"Budget of {limit} USD reached (spent {spent} USD).")
    {
        Limit = limit;
        Spent = spent;
    }
}

/// <summary>Thread-safe token and cost accumulator with an optional budget limit.</summary>
public sealed class UsageTracker
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ModelPrice> _prices = new(StringComparer.OrdinalIgnoreCase);
    private long _input;
    private long _output;
    private decimal _cost;

    /// <summary>Optional spending cap in USD. Calls are blocked once it is reached.</summary>
    public decimal? BudgetLimit { get; set; }

    public long InputTokens { get { lock (_gate) return _input; } }
    public long OutputTokens { get { lock (_gate) return _output; } }
    public decimal TotalCost { get { lock (_gate) return _cost; } }

    /// <summary>Registers the price for a model id (case-insensitive).</summary>
    public UsageTracker SetPrice(string model, ModelPrice price)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        ArgumentNullException.ThrowIfNull(price);
        lock (_gate) _prices[model] = price;
        return this;
    }

    /// <summary>Adds usage and returns the cost of this call (0 if the model has no price).</summary>
    public decimal Record(string? model, long inputTokens, long outputTokens)
    {
        lock (_gate)
        {
            _input += inputTokens;
            _output += outputTokens;
            var cost = 0m;
            if (model is not null && _prices.TryGetValue(model, out var p))
                cost = inputTokens * p.InputPerMillion / 1_000_000m
                     + outputTokens * p.OutputPerMillion / 1_000_000m;
            _cost += cost;
            return cost;
        }
    }

    public void EnsureWithinBudget()
    {
        lock (_gate)
        {
            if (BudgetLimit is { } limit && _cost >= limit)
                throw new BudgetExceededException(limit, _cost);
        }
    }
}

/// <summary>Chat client wrapper that records usage and enforces the budget.</summary>
public sealed class CostTrackingChatClient : DelegatingChatClient
{
    private readonly UsageTracker _tracker;

    public CostTrackingChatClient(IChatClient innerClient, UsageTracker tracker) : base(innerClient)
    {
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
    }

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        _tracker.EnsureWithinBudget();
        var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        _tracker.Record(
            response.ModelId ?? options?.ModelId,
            response.Usage?.InputTokenCount ?? 0,
            response.Usage?.OutputTokenCount ?? 0);
        return response;
    }
}

public static class CostTrackingExtensions
{
    /// <summary>Wraps the client so every call is counted against <paramref name="tracker"/>.</summary>
    public static IChatClient WithCostTracking(this IChatClient client, UsageTracker tracker)
        => new CostTrackingChatClient(client, tracker);
}
