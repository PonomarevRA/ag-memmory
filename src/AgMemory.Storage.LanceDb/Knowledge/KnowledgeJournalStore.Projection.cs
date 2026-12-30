using System.Text.Json;
using AgMemory.Contracts;
using Microsoft.Data.Sqlite;

namespace AgMemory.Storage.LanceDb;

public sealed partial class KnowledgeJournalStore
{
    public bool SupportsIndexedWrites => !_taskWorking;

    /// <summary>Load only the requested exact source keys. An empty request returns bounded profile state.</summary>
    public Task<KnowledgeState> ReadProjectionAsync(string profile, IReadOnlyCollection<string> sourceIds,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(sourceIds);
        if (sourceIds.Count > 1024) throw new ArgumentOutOfRangeException(nameof(sourceIds));
        return ReadSliceAsync(profile, sourceIds, 0, 0, token);
    }

    /// <summary>Orders source keys before fetching event bodies. Access checks remain the caller's responsibility.</summary>
    public Task<KnowledgeState> ReadPageAsync(string profile, int offset, int limit, CancellationToken token = default)
    {
        if (offset < 0 || limit is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(limit));
        return ReadSliceAsync(profile, null, offset, limit, token);
    }

    /// <summary>Read the page and its dependencies while holding a single namespace lease.</summary>
    private async Task<KnowledgeState> ReadSliceAsync(string profile, IReadOnlyCollection<string>? ids,
        int offset, int limit, CancellationToken token)
    {
        if (_taskWorking) throw new InvalidOperationException("Requires a knowledge namespace.");
        var path = _legacy.PrepareMigrationLease(profile);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var db = await OpenProfileAsync(profile, path, false, token).ConfigureAwait(false);
            if (db is null) return new();
            var state = ReadState(db, profile);
            if (ids is null)
            {
                using var page = Command(db, "SELECT source FROM metadata WHERE profile=$p ORDER BY source LIMIT $n OFFSET $o", profile);
                page.Parameters.AddWithValue("$o", offset);
                page.Parameters.AddWithValue("$n", limit);
                var keys = new List<string>();
                using var reader = page.ExecuteReader();
                while (reader.Read()) keys.Add(reader.GetString(0));
                ids = keys;
            }
            LoadCollections(db, profile, state, ids, token);
            return state;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Resolve one presentation without deserializing unrelated votes or lifetime history.</summary>
    public async Task<KnowledgePresentation?> ReadPresentationAsync(string profile, string receipt, CancellationToken token = default)
    {
        if (_taskWorking) throw new InvalidOperationException("Requires a knowledge namespace.");
        var path = _legacy.PrepareMigrationLease(profile);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var db = await OpenProfileAsync(profile, path, false, token).ConfigureAwait(false);
            return db is null ? null : Presentation(db, profile, receipt);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Look up a presentation by its immutable receipt within the selected profile.</summary>
    private static KnowledgePresentation? Presentation(SqliteConnection db, string profile, string receipt)
    {
        using var cmd = Command(db, "SELECT json FROM presentations WHERE profile=$p AND key=$k", profile, key:receipt);
        return cmd.ExecuteScalar() is string json ? Decode<KnowledgePresentation>(json) : null;
    }

    /// <summary>A null filter is reserved for explicit full exports and backwards-compatible reads.</summary>
    private static void LoadCollections(SqliteConnection db, string profile, KnowledgeState state,
        IReadOnlyCollection<string>? ids, CancellationToken token)
    {
        if (ids?.Count == 0) return;
        var keys = ids is null ? null : JsonSerializer.Serialize(ids);
        LoadRows(db, profile, keys, "SELECT source,json FROM metadata WHERE profile=$p", state.Metadata, token);
        // SQLite may otherwise choose a scan over every key in the profile for a one-source request.
        var presentations = keys is null
            ? "SELECT key,json FROM presentations WHERE profile=$p"
            : "SELECT key,json FROM presentations INDEXED BY presentation_source WHERE profile=$p";
        var feedback = keys is null
            ? "SELECT key,json FROM feedback WHERE profile=$p"
            : "SELECT key,json FROM feedback INDEXED BY feedback_source WHERE profile=$p";
        LoadRows(db, profile, keys, presentations, state.Presentations, token);
        LoadRows(db, profile, keys, feedback, state.Feedback, token);
    }

    /// <summary>Bind a single JSON list to indexed source lookups, including cold keys.</summary>
    private static void LoadRows<T>(SqliteConnection db, string profile, string? keys, string query,
        Dictionary<string,T> target, CancellationToken token)
    {
        if (keys is not null) query += " AND source IN (SELECT value FROM json_each($k))";
        using var cmd = Command(db, query, profile, key:keys);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            target.Add(reader.GetString(0), Decode<T>(reader.GetString(1)));
        }
    }

    /// <summary>Never treat a stored null as a missing row.</summary>
    private static T Decode<T>(string json) => JsonSerializer.Deserialize<T>(json)
        ?? throw new InvalidDataException("Invalid journal row.");
}
