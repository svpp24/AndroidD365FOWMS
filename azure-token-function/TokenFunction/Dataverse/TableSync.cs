// One table's rows compared with what was sent before: only new and changed rows go, and those that are gone are marked.
// What was sent is kept as name -> a hash of the row (files under dataverse/ in the hsmo-sku container), so a run never
// reads Dataverse to find out. Losing it costs one full send; the rows are the same ones, by name.
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace HsMobileOps.TokenFunction.Dataverse;

/// <param name="more">False once the run's time is up: what is left waits for the next run.</param>
public sealed class TableSync(IDataverse dataverse, string table, Dictionary<string, ulong> sent, Func<bool> more, ILogger logger)
{
    public const int RowsPerSend = 500, MaxPending = 10_000;
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DataverseRow Row, ulong Hash)> _pending = new(StringComparer.OrdinalIgnoreCase);
    private bool _refused;

    /// <summary>Rows sent, the removals included.</summary>
    public int Sent { get; private set; }
    /// <summary>More changed rows were offered than are kept in memory: send, then offer the same rows again.</summary>
    public bool Full { get; private set; }
    /// <summary>The time was up before everything was sent.</summary>
    public bool Stopped { get; private set; }
    /// <summary>Dataverse has everything offered.</summary>
    public bool Complete => !Stopped && !_refused && _pending.Count == 0;

    public static ulong Hash(object value) => BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    /// <summary>A row as it is now. The first of two rows with the same name counts.</summary>
    public void Offer(DataverseRow? row)
    {
        if (row is null || _seen.Contains(row.Name) || _pending.ContainsKey(row.Name)) return;
        var hash = Hash(row.Values);
        if (sent.TryGetValue(row.Name, out var before) && before == hash) _seen.Add(row.Name);
        else if (_pending.Count >= MaxPending) Full = true;
        else _pending[row.Name] = (row, hash);
    }

    public async Task SendAsync(CancellationToken ct)
    {
        foreach (var chunk in _pending.Values.Chunk(RowsPerSend))
        {
            if (!more()) { Stopped = true; break; }
            var refused = await dataverse.UpsertAsync(table, chunk.Select(c => c.Row).ToList(), ct);
            foreach (var (row, hash) in chunk)
            {
                _seen.Add(row.Name);
                if (!Refused(refused, row.Name)) { sent[row.Name] = hash; Sent++; }
            }
        }
        _pending.Clear();
        Full = false;
    }

    /// <summary>Marks the rows sent before and not offered this time. Only after every row was offered.</summary>
    public async Task RemoveMissingAsync(IReadOnlyDictionary<string, object?> gone, CancellationToken ct)
    {
        if (Stopped) return;
        foreach (var chunk in sent.Keys.Where(n => !_seen.Contains(n)).ToList().Chunk(RowsPerSend))
        {
            if (!more()) { Stopped = true; return; }
            var refused = await dataverse.UpsertAsync(table, chunk.Select(n => new DataverseRow(n, gone)).ToList(), ct);
            foreach (var name in chunk)
                if (!Refused(refused, name)) { sent.Remove(name); Sent++; }
        }
    }

    private bool Refused(IReadOnlyDictionary<string, string> refused, string name)
    {
        if (!refused.TryGetValue(name, out var why)) return false;
        _refused = true;
        logger.LogWarning("dataverse {Table}: row {Name} refused: {Why}", table, name, why);
        return true;
    }
}
