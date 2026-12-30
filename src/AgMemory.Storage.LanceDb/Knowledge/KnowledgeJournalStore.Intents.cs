using System.Text.Json;
using AgMemory.Contracts;
using Microsoft.Data.Sqlite;

namespace AgMemory.Storage.LanceDb;

/// <summary>Fixed-authority internal locator and explicit classification. Never stores canonical text or an expiring token.</summary>
internal sealed record KnowledgeMetadataIntent(KnowledgeMetadata Metadata, long ExpectedRevision, long? ResultRevision = null);

public sealed partial class KnowledgeJournalStore
{
    public const int MaximumPendingIntents = 4096;

    /// <summary>Discovery and normal reads never create a retry queue.</summary>
    private static bool HasIntents(SqliteConnection db)
    {
        using var check = Command(db, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='pending_intents'");
        return check.ExecuteScalar() is not null;
    }

    /// <summary>Looks up an intent only with its actor-bound operation digest in the configured knowledge profile.</summary>
    internal async Task<(KnowledgeMetadataIntent? Intent, bool HasQueue)> ReadIntentAsync(string profile, string digest, CancellationToken token)
    {
        if (_taskWorking) throw new InvalidOperationException("Requires a knowledge namespace.");
        var path = _legacy.PrepareMigrationLease(profile);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var db = await OpenProfileAsync(profile, path, false, token).ConfigureAwait(false);
            return db is null || !HasIntents(db) ? (null, false) : (ReadIntent(db, profile, digest), true);
        }
        finally { _gate.Release(); }
    }

    /// <summary>A digest binds at most one immutable payload. A full queue never evicts another pending operation.</summary>
    internal async Task<bool> DeferMetadataAsync(string profile, string digest, string issuer, string requestKey,
        KnowledgeMetadataIntent intent, CancellationToken token)
    {
        if (_taskWorking || intent.ResultRevision is not null || intent.ExpectedRevision < 0 ||
            intent.Metadata.Applicability.Length > 1000 || intent.Metadata.SourceId.Length > 200 || digest.Length != 64 ||
            requestKey.Length is < 1 or > 100 || issuer.Length != 64)
            throw new ArgumentException("Invalid deferred classification.");
        var path = _legacy.PrepareMigrationLease(profile);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var db = await OpenProfileAsync(profile, path, true, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("Knowledge profile unavailable.");
            Execute(db, """
                CREATE TABLE IF NOT EXISTS pending_intents(
                    profile TEXT NOT NULL, digest TEXT NOT NULL, issuer TEXT NOT NULL, request TEXT, json TEXT NOT NULL,
                    created INTEGER NOT NULL, attempted INTEGER NOT NULL DEFAULT 0, result INTEGER,
                    PRIMARY KEY(profile,digest)) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS open_intents ON pending_intents(profile,issuer,attempted,created) WHERE result IS NULL;
                """);
            if (ReadIntent(db, profile, digest) is { } prior)
            {
                if (prior != intent) throw new InvalidOperationException("request_conflict");
                return true;
            }
            using var count = Command(db, "SELECT count(*) FROM pending_intents WHERE result IS NULL");
            if (Convert.ToInt32(count.ExecuteScalar()) >= MaximumPendingIntents) return false;
            token.ThrowIfCancellationRequested();
            using var save = Command(db, """
                INSERT INTO pending_intents(profile,digest,issuer,request,json,created)
                VALUES($p,$k,$issuer,$request,$j,unixepoch())
                """, profile, key: digest, json: JsonSerializer.Serialize(intent));
            save.Parameters.AddWithValue("$issuer", issuer);
            save.Parameters.AddWithValue("$request", requestKey);
            save.ExecuteNonQuery();
            return true;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Reserve at most one automatic retry for this issuer when receipts have space.
    /// A crash or unresolved conflict leaves the operation visible for deliberate reconciliation by its original key.</summary>
    internal async Task<string?> ClaimDeferredAsync(string profile, string issuer, CancellationToken token)
    {
        if (_taskWorking) throw new InvalidOperationException("Requires a knowledge namespace.");
        var path = _legacy.PrepareMigrationLease(profile);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var db = await OpenProfileAsync(profile, path, false, token).ConfigureAwait(false);
            if (db is null || !HasIntents(db)) return null;
            using var claim = Command(db, """
                UPDATE pending_intents SET attempted=1
                WHERE profile=$p AND digest=(
                    SELECT digest FROM pending_intents
                    WHERE profile=$p AND issuer=$issuer AND attempted=0 AND result IS NULL
                    ORDER BY created,digest LIMIT 1)
                AND (SELECT n FROM receipt_total)<$v RETURNING request
                """, profile, MaximumRequests);
            claim.Parameters.AddWithValue("$issuer", issuer);
            token.ThrowIfCancellationRequested();
            return claim.ExecuteScalar() as string;
        }
        finally { _gate.Release(); }
    }

    /// <summary>After durable confirmation keep only a compact replay locator. A crash before this update replays the journal receipt.</summary>
    internal async Task ConfirmIntentAsync(string profile, string digest, KnowledgeMetadataIntent intent, long revision, CancellationToken token)
    {
        if (_taskWorking) throw new InvalidOperationException("Requires a knowledge namespace.");
        var path = _legacy.PrepareMigrationLease(profile);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var db = await OpenProfileAsync(profile, path, false, token).ConfigureAwait(false)
                ?? throw new InvalidDataException("Knowledge profile unavailable.");
            var compact = intent with { Metadata = intent.Metadata with { Applicability = string.Empty }, ResultRevision = revision };
            using var save = Command(db, """
                UPDATE pending_intents SET json=$j,result=$v,request=NULL
                WHERE profile=$p AND digest=$k AND result IS NULL AND json=$expected
                """, profile, revision, JsonSerializer.Serialize(compact), digest);
            save.Parameters.AddWithValue("$expected", JsonSerializer.Serialize(intent));
            if (save.ExecuteNonQuery() == 0 && ReadIntent(db, profile, digest) != compact)
                throw new InvalidOperationException("request_conflict");
        }
        finally { _gate.Release(); }
    }

    /// <summary>Decodes a single private payload; corrupted data cannot appear as an absent operation.</summary>
    private static KnowledgeMetadataIntent? ReadIntent(SqliteConnection db, string profile, string digest)
    {
        using var command = Command(db, "SELECT json FROM pending_intents WHERE profile=$p AND digest=$k", profile, key: digest);
        return command.ExecuteScalar() is string json ? Decode<KnowledgeMetadataIntent>(json) : null;
    }
}
