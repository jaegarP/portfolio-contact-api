using System.Collections.Concurrent;

namespace ContactApi.Core.Ops;

/// <summary>
/// Storage for Xolve Ops records, kept as JSON documents grouped by kind ("staff", "lead", "job", ...).
/// Implementations: Azure Table Storage (ContactApi), in-memory (tests).
/// </summary>
public interface IOpsStore
{
    /// <summary>Every document of a kind, ordered by id (ascending). <paramref name="max"/> limits the count.</summary>
    Task<IReadOnlyList<string>> ListAsync(string kind, int? max, CancellationToken ct);

    Task<string?> GetAsync(string kind, string id, CancellationToken ct);

    /// <summary>Insert or replace.</summary>
    Task PutAsync(string kind, string id, string json, CancellationToken ct);

    /// <summary>Insert only. Returns false if a document with this id already exists.</summary>
    Task<bool> AddAsync(string kind, string id, string json, CancellationToken ct);

    Task DeleteAsync(string kind, string id, CancellationToken ct);
}

public sealed class InMemoryOpsStore : IOpsStore
{
    private readonly ConcurrentDictionary<(string, string), string> _docs = new();

    public Task<IReadOnlyList<string>> ListAsync(string kind, int? max, CancellationToken ct)
    {
        IEnumerable<string> q = _docs.Where(d => d.Key.Item1 == kind).OrderBy(d => d.Key.Item2, StringComparer.Ordinal).Select(d => d.Value);
        if (max is { } m) q = q.Take(m);
        return Task.FromResult<IReadOnlyList<string>>(q.ToList());
    }

    public Task<string?> GetAsync(string kind, string id, CancellationToken ct) =>
        Task.FromResult(_docs.TryGetValue((kind, id), out var v) ? v : null);

    public Task PutAsync(string kind, string id, string json, CancellationToken ct)
    {
        _docs[(kind, id)] = json;
        return Task.CompletedTask;
    }

    public Task<bool> AddAsync(string kind, string id, string json, CancellationToken ct) =>
        Task.FromResult(_docs.TryAdd((kind, id), json));

    public Task DeleteAsync(string kind, string id, CancellationToken ct)
    {
        _docs.TryRemove((kind, id), out _);
        return Task.CompletedTask;
    }
}
