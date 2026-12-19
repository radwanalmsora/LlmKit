# Almsora.LlmKit

Reliable building blocks for LLM apps in .NET, built on `Microsoft.Extensions.AI`.

- **Typed structured output**: get a validated C# object back from any `IChatClient`. Invalid answers are sent back to the model with the exact errors so it can fix itself.
- **Cost and token tracking**: count tokens, compute USD cost per model, and stop at a budget limit.

Works with any provider that exposes `IChatClient` (OpenAI, Azure OpenAI, Anthropic, Ollama, ...).

## Install

```bash
dotnet add package Almsora.LlmKit
```

## Structured output

```csharp
using Almsora.LlmKit;
using System.ComponentModel.DataAnnotations;

public class Invoice
{
    [Required] public string Customer { get; set; } = "";
    [Range(0, 1_000_000)] public decimal Total { get; set; }
}

var result = await chatClient.GetStructuredAsync<Invoice>(
    "Extract the invoice: ACME Corp owes 1250.50 USD",
    new StructuredOutputOptions<Invoice>
    {
        MaxRetries = 2,
        Validate = i => i.Total == 0 ? new[] { "Total cannot be zero." } : Array.Empty<string>()
    });

Console.WriteLine(result.Value.Customer);   // ACME Corp
Console.WriteLine(result.Attempts);         // 1
```

## Cost tracking and budget

```csharp
var tracker = new UsageTracker { BudgetLimit = 5m }          // USD
    .SetPrice("your-model-id", new ModelPrice(InputPerMillion: 3m, OutputPerMillion: 15m));

IChatClient client = innerClient.WithCostTracking(tracker);

await client.GetResponseAsync("Hello");
Console.WriteLine($"{tracker.InputTokens} in / {tracker.OutputTokens} out = ${tracker.TotalCost}");
// Throws BudgetExceededException once the limit is reached.
```

Prices are supplied by you, so they never go stale.

## Notes

- Streaming calls are not tracked yet.
- License: MIT
