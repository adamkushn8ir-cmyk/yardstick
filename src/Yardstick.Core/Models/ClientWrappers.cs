using System.Text.Json;

namespace Yardstick.Models;

/// <summary>Tries again when a model is briefly unavailable, waiting longer each time.</summary>
public sealed class RetryingClient(IModelClient inner, int attempts = 4, Func<TimeSpan, CancellationToken, Task>? wait = null) : IModelClient
{
    private readonly Func<TimeSpan, CancellationToken, Task> _wait = wait ?? Task.Delay;

    public async Task<ModelAnswer> CompleteAsync(ModelRequest request, CancellationToken cancellation)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await inner.CompleteAsync(request, cancellation);
            }
            catch (ModelException exception) when (exception.Retryable && attempt < attempts)
            {
                // 1, 2, 4 seconds, with a little randomness so parallel requests do not all return at once.
                // If the provider said how long to wait, that is the wait.
                var backoff = TimeSpan.FromSeconds(Math.Pow(2, attempt - 1) * (0.75 + Random.Shared.NextDouble() / 2));
                await _wait(exception.RetryAfter ?? backoff, cancellation);
            }
        }
    }
}

/// <summary>Spaces requests out so a provider's limit is never hit in the first place.</summary>
public sealed class PacedClient(IModelClient inner, double requestsPerMinute, TimeProvider? time = null, Func<TimeSpan, CancellationToken, Task>? wait = null) : IModelClient
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Func<TimeSpan, CancellationToken, Task> _wait = wait ?? Task.Delay;
    private readonly TimeSpan _gap = TimeSpan.FromMinutes(1 / requestsPerMinute);
    private readonly Lock _lock = new();
    private DateTimeOffset _next = DateTimeOffset.MinValue;

    public async Task<ModelAnswer> CompleteAsync(ModelRequest request, CancellationToken cancellation)
    {
        TimeSpan delay;
        lock (_lock)
        {
            var now = _time.GetUtcNow();
            var slot = _next > now ? _next : now;
            _next = slot + _gap;
            delay = slot - now;
        }
        if (delay > TimeSpan.Zero) await _wait(delay, cancellation);
        return await inner.CompleteAsync(request, cancellation);
    }
}

/// <summary>
/// Keeps every answer on disk, filed under what was asked and of which model. Running the same
/// suite again then costs nothing and gives the same answers, so only what changed is paid for.
/// </summary>
public sealed class CachingClient(IModelClient inner, ModelTarget target, string directory) : IModelClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<ModelAnswer> CompleteAsync(ModelRequest request, CancellationToken cancellation)
    {
        var key = Suites.Hashing.Full(target.Identity + "\n" + JsonSerializer.Serialize(request, Json));
        var path = Path.Combine(directory, key[..2], key + ".json");
        if (File.Exists(path))
        {
            try
            {
                if (JsonSerializer.Deserialize<ModelAnswer>(await File.ReadAllTextAsync(path, cancellation), Json) is { } cached) return cached with { FromCache = true };
            }
            catch (JsonException)
            {
                // A damaged entry is as good as a missing one: ask again and overwrite it.
            }
        }

        var answer = await inner.CompleteAsync(request, cancellation);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(answer, Json), cancellation);
        File.Move(temporary, path, overwrite: true);
        return answer;
    }
}

public static class ModelClients
{
    /// <summary>The client for a target, with pacing, retries and the cache around it.</summary>
    public static IModelClient Create(ModelTarget target, HttpClient http, string? cacheDirectory)
    {
        string? key = null;
        if (target.KeyVariable is { } variable)
        {
            key = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrEmpty(key)) throw new Suites.SuiteException($"Model '{target.Name}' reads its API key from {variable}, which is not set.");
        }

        IModelClient client = new HttpModelClient(target, http, key);
        if (target.RequestsPerMinute is { } pace) client = new PacedClient(client, pace);
        client = new RetryingClient(client);
        return cacheDirectory is null ? client : new CachingClient(client, target, cacheDirectory);
    }
}
