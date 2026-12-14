using Azure;
using Azure.Data.Tables;
using ContactApi.Core.Ops;

namespace ContactApi.Services;

/// <summary>
/// Xolve Ops records in Azure Table Storage (table "XolveOps"): PartitionKey = kind ("staff", "lead", ...),
/// RowKey = id, and the JSON document split over properties J0, J1, ... (a table property holds at most 32K characters).
/// </summary>
public sealed class TableOpsStore(TableClient table) : IOpsStore
{
    private const int ChunkChars = 30_000;
    private bool _ready;

    private async Task ReadyAsync(CancellationToken ct)
    {
        if (_ready) return;
        await table.CreateIfNotExistsAsync(ct);
        _ready = true;
    }

    public async Task<IReadOnlyList<string>> ListAsync(string kind, int? max, CancellationToken ct)
    {
        await ReadyAsync(ct);
        var list = new List<string>();
        await foreach (var e in table.QueryAsync<TableEntity>(TableClient.CreateQueryFilter($"PartitionKey eq {kind}"), maxPerPage: 1000, cancellationToken: ct))
        {
            list.Add(Join(e));
            if (max is { } m && list.Count >= m) break;
        }
        return list;
    }

    public async Task<string?> GetAsync(string kind, string id, CancellationToken ct)
    {
        await ReadyAsync(ct);
        var r = await table.GetEntityIfExistsAsync<TableEntity>(kind, id, cancellationToken: ct);
        return r.HasValue ? Join(r.Value!) : null;
    }

    public async Task PutAsync(string kind, string id, string json, CancellationToken ct)
    {
        await ReadyAsync(ct);
        await table.UpsertEntityAsync(Split(kind, id, json), TableUpdateMode.Replace, ct);
    }

    public async Task<bool> AddAsync(string kind, string id, string json, CancellationToken ct)
    {
        await ReadyAsync(ct);
        try
        {
            await table.AddEntityAsync(Split(kind, id, json), ct);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 409) { return false; }
    }

    public async Task DeleteAsync(string kind, string id, CancellationToken ct)
    {
        await ReadyAsync(ct);
        await table.DeleteEntityAsync(kind, id, ETag.All, ct);
    }

    private static TableEntity Split(string kind, string id, string json)
    {
        var e = new TableEntity(kind, id);
        var n = 0;
        for (var i = 0; i < json.Length || n == 0; i += ChunkChars, n++)
            e[$"J{n}"] = json.Substring(i, Math.Min(ChunkChars, json.Length - i));
        e["Parts"] = n;
        return e;
    }

    private static string Join(TableEntity e)
    {
        var parts = e.GetInt32("Parts") ?? 1;
        return string.Concat(Enumerable.Range(0, parts).Select(i => e.GetString($"J{i}") ?? ""));
    }
}
