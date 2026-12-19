using System.ComponentModel.DataAnnotations;
using Almsora.LlmKit;
using Microsoft.Extensions.AI;

namespace LlmKit.Tests;

public class Person
{
    [Required] public string Name { get; set; } = "";
    [Range(0, 150)] public int Age { get; set; }
}

internal sealed class FakeClient : IChatClient
{
    private readonly Queue<string> _replies;
    public int Calls { get; private set; }

    public FakeClient(params string[] replies) => _replies = new Queue<string>(replies);

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Calls++;
        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, _replies.Dequeue()))
        {
            ModelId = "test-model",
            Usage = new UsageDetails { InputTokenCount = 1000, OutputTokenCount = 500 }
        };
        return Task.FromResult(response);
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose() { }
}

public class StructuredTests
{
    [Fact]
    public async Task Succeeds_on_first_try()
    {
        var client = new FakeClient("{\"name\":\"Ali\",\"age\":30}");
        var r = await client.GetStructuredAsync<Person>("who?");
        Assert.Equal("Ali", r.Value.Name);
        Assert.Equal(1, r.Attempts);
    }

    [Fact]
    public async Task Extracts_json_from_markdown_fence()
    {
        var client = new FakeClient("Here you go:\n```json\n{\"name\":\"Sara\",\"age\":22}\n```");
        var r = await client.GetStructuredAsync<Person>("who?");
        Assert.Equal("Sara", r.Value.Name);
    }

    [Fact]
    public async Task Retries_after_invalid_json()
    {
        var client = new FakeClient("not json at all", "{\"name\":\"Omar\",\"age\":40}");
        var r = await client.GetStructuredAsync<Person>("who?");
        Assert.Equal(2, r.Attempts);
        Assert.Equal(2, client.Calls);
    }

    [Fact]
    public async Task Retries_after_validation_error()
    {
        var client = new FakeClient("{\"name\":\"X\",\"age\":999}", "{\"name\":\"X\",\"age\":50}");
        var r = await client.GetStructuredAsync<Person>("who?");
        Assert.Equal(50, r.Value.Age);
        Assert.Equal(2, r.Attempts);
    }

    [Fact]
    public async Task Custom_validation_is_applied()
    {
        var client = new FakeClient("{\"name\":\"bad\",\"age\":10}", "{\"name\":\"good\",\"age\":10}");
        var opts = new StructuredOutputOptions<Person>
        {
            Validate = p => p.Name == "bad" ? new[] { "Name must not be 'bad'." } : Array.Empty<string>()
        };
        var r = await client.GetStructuredAsync("who?", opts);
        Assert.Equal("good", r.Value.Name);
    }

    [Fact]
    public async Task Throws_after_retries_exhausted()
    {
        var client = new FakeClient("nope", "nope", "nope");
        var ex = await Assert.ThrowsAsync<StructuredOutputException>(
            () => client.GetStructuredAsync<Person>("who?"));
        Assert.Equal(3, ex.Attempts);
    }
}

public class CostTests
{
    [Fact]
    public async Task Tracks_tokens_and_cost()
    {
        var tracker = new UsageTracker().SetPrice("test-model", new ModelPrice(3m, 15m));
        var client = new FakeClient("hi").WithCostTracking(tracker);
        await client.GetResponseAsync(new[] { new ChatMessage(ChatRole.User, "hello") });
        Assert.Equal(1000, tracker.InputTokens);
        Assert.Equal(500, tracker.OutputTokens);
        Assert.Equal(0.0105m, tracker.TotalCost);
    }

    [Fact]
    public async Task Blocks_calls_after_budget_reached()
    {
        var tracker = new UsageTracker { BudgetLimit = 0.01m }
            .SetPrice("test-model", new ModelPrice(3m, 15m));
        var client = new FakeClient("one", "two").WithCostTracking(tracker);
        var msgs = new[] { new ChatMessage(ChatRole.User, "hello") };
        await client.GetResponseAsync(msgs);
        await Assert.ThrowsAsync<BudgetExceededException>(() => client.GetResponseAsync(msgs));
    }
}
