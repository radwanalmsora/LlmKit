using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace Almsora.LlmKit;

/// <summary>Options for <see cref="ChatClientStructuredExtensions.GetStructuredAsync{T}"/>.</summary>
public sealed class StructuredOutputOptions<T> where T : class
{
    /// <summary>How many times to ask the model to fix its answer. Default 2.</summary>
    public int MaxRetries { get; set; } = 2;

    /// <summary>Extra instructions appended to the system prompt.</summary>
    public string? SystemPrompt { get; set; }

    /// <summary>Custom validation. Return error messages, or nothing if valid.</summary>
    public Func<T, IEnumerable<string>>? Validate { get; set; }

    /// <summary>Validate System.ComponentModel.DataAnnotations attributes. Default true.</summary>
    public bool UseDataAnnotations { get; set; } = true;

    /// <summary>Serializer options. Default: web defaults + string enums.</summary>
    public JsonSerializerOptions? JsonOptions { get; set; }
}

/// <summary>A successfully parsed and validated result.</summary>
public sealed record StructuredResult<T>(T Value, int Attempts, ChatResponse Response);

/// <summary>Thrown when the model could not produce a valid object within the retry limit.</summary>
public sealed class StructuredOutputException : Exception
{
    public int Attempts { get; }
    public string LastRawText { get; }
    public IReadOnlyList<string> Errors { get; }

    public StructuredOutputException(int attempts, string lastRawText, IReadOnlyList<string> errors)
        : base($"Model failed to return valid output after {attempts} attempt(s): {string.Join("; ", errors)}")
    {
        Attempts = attempts;
        LastRawText = lastRawText;
        Errors = errors;
    }
}

public static class ChatClientStructuredExtensions
{
    private static readonly JsonSerializerOptions DefaultJson = CreateDefaultJson();

    private static JsonSerializerOptions CreateDefaultJson()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }

    /// <summary>
    /// Asks the model for a JSON object of type <typeparamref name="T"/>, validates it,
    /// and on failure sends the errors back to the model so it can correct itself.
    /// </summary>
    public static async Task<StructuredResult<T>> GetStructuredAsync<T>(
        this IChatClient client,
        string prompt,
        StructuredOutputOptions<T>? options = null,
        ChatOptions? chatOptions = null,
        CancellationToken cancellationToken = default) where T : class
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        options ??= new StructuredOutputOptions<T>();
        var json = options.JsonOptions ?? DefaultJson;

        var schema = AIJsonUtilities.CreateJsonSchema(typeof(T), serializerOptions: json);
        var system =
            "You are a JSON API. Respond with ONLY one JSON value that conforms to this JSON Schema. " +
            "No prose and no markdown.\nSchema:\n" + schema.ToString();
        if (!string.IsNullOrWhiteSpace(options.SystemPrompt))
            system += "\n\n" + options.SystemPrompt;

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, system),
            new(ChatRole.User, prompt)
        };

        var opts = chatOptions?.Clone() ?? new ChatOptions();
        opts.ResponseFormat = ChatResponseFormat.Json;

        var maxAttempts = Math.Max(0, options.MaxRetries) + 1;
        var errors = new List<string>();
        var raw = string.Empty;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var response = await client.GetResponseAsync(messages, opts, cancellationToken).ConfigureAwait(false);
            raw = response.Text ?? string.Empty;

            errors = Check(raw, options, json, out var value);
            if (errors.Count == 0 && value is not null)
                return new StructuredResult<T>(value, attempt, response);

            messages.Add(new ChatMessage(ChatRole.Assistant, raw));
            messages.Add(new ChatMessage(ChatRole.User,
                "Your previous reply was invalid:\n- " + string.Join("\n- ", errors) +
                "\nReturn ONLY the corrected JSON."));
        }

        throw new StructuredOutputException(maxAttempts, raw, errors);
    }

    private static List<string> Check<T>(
        string raw, StructuredOutputOptions<T> o, JsonSerializerOptions json, out T? value) where T : class
    {
        value = null;
        var errors = new List<string>();

        var jsonText = JsonExtractor.Extract(raw);
        if (jsonText is null)
        {
            errors.Add("No JSON found in the reply.");
            return errors;
        }

        try
        {
            value = JsonSerializer.Deserialize<T>(jsonText, json);
        }
        catch (JsonException ex)
        {
            errors.Add("Invalid JSON: " + ex.Message);
            return errors;
        }

        if (value is null)
        {
            errors.Add("The JSON value was null.");
            return errors;
        }

        if (o.UseDataAnnotations)
        {
            var results = new List<ValidationResult>();
            if (!Validator.TryValidateObject(value, new ValidationContext(value), results, true))
                errors.AddRange(results.Select(r => r.ErrorMessage ?? "Validation failed."));
        }

        if (o.Validate is not null)
            errors.AddRange(o.Validate(value));

        return errors;
    }
}

internal static class JsonExtractor
{
    /// <summary>Finds the JSON payload in text, ignoring markdown fences and surrounding prose.</summary>
    internal static string? Extract(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim();
        var start = s.IndexOfAny(new[] { '{', '[' });
        if (start < 0) return null;
        var close = s[start] == '{' ? '}' : ']';
        var end = s.LastIndexOf(close);
        if (end <= start) return null;
        return s.Substring(start, end - start + 1);
    }
}
