using System.Text.Json;
using AgMemory.Contracts;
using Microsoft.Data.Sqlite;

namespace AgMemory.Storage.LanceDb;

/// <summary>
/// Transactional state and durable receipt ledger. The first access to an existing v1 profile imports it under the shared lease.
/// Receipts are never evicted: the namespace has a one-million-receipt bound; the database has a 512 MiB bound.
/// Preserved v1 files and transient SQLite rollback journals are separate from that database-byte quota.
/// </summary>
public sealed partial class KnowledgeJournalStore : IIndexedKnowledgeStore
{
    private readonly string _directory;
    private readonly string _database;
    private readonly string _connectionString;
    private readonly StorageLeaseGate _gate;
    private readonly bool _taskWorking;
    private readonly KnowledgeFileStore _legacy;
    private readonly Action<string>? _checkpoint;
    private readonly int _maximumRequests;
    private const int MaximumStateBytes = 8 * 1024 * 1024;
    public const int MaximumDatabaseBytes = 512 * 1024 * 1024;
    public const int MaximumReceiptCount = 1_000_000;
    private const int DatabasePageSize = 4096;
    private static readonly string JournalPragmas =
        $"PRAGMA journal_mode=DELETE; PRAGMA synchronous=FULL; PRAGMA max_page_count={MaximumDatabaseBytes / DatabasePageSize};";
    public int MaximumRequests => _maximumRequests;
    public bool ReadsDetachedState => true;

    /// <summary>Selects only the server-configured knowledge namespace; construction performs no I/O or automatic migration.</summary>
    public KnowledgeJournalStore(string storagePath, bool taskWorking = false)
        : this(storagePath, taskWorking, null) { }

    /// <summary>Internal fault/resource-test seam; production uses the fixed maximum and exposes no fault command over MCP.</summary>
    internal KnowledgeJournalStore(string storagePath, bool taskWorking, Action<string>? checkpoint, int maximumRequests = MaximumReceiptCount)
    {
        if (maximumRequests is < 1 or > MaximumReceiptCount) throw new ArgumentOutOfRangeException(nameof(maximumRequests));
        _maximumRequests = maximumRequests;
        _taskWorking = taskWorking;
        _checkpoint = checkpoint;
        _directory = Path.Combine(Path.GetFullPath(storagePath), taskWorking ? ".agmemory-working" : ".agmemory-knowledge");
        _database = Path.Combine(_directory, "knowledge-v2.sqlite");
        _connectionString = new SqliteConnectionStringBuilder { DataSource = _database, Pooling = false }.ToString();
        _gate = new(_directory, taskWorking ? ".working.lock" : ".knowledge.lock");
        _legacy = taskWorking ? KnowledgeFileStore.ForTaskWorking(storagePath) : new(storagePath);
    }

    /// <summary>Imports or creates the selected profile under its namespace lease and validates the resulting aggregate.</summary>
    public async Task MigrateAsync(string profileKey, CancellationToken token = default)
    {
        var path = _legacy.PrepareMigrationLease(profileKey);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var connection = await OpenProfileAsync(profileKey, path, create: true, token).ConfigureAwait(false);
            ReadState(connection!, profileKey);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Opens a profile under its namespace lease. Task migration must finish before an existing task can be used.
    /// </summary>
    /// <param name="profile">Exact profile selected by the caller.</param>
    /// <param name="path">Validated file path for this profile.</param>
    /// <param name="create">Allow an empty profile to be fenced before its first write.</param>
    /// <param name="token">Cancels migration between durable checkpoints.</param>
    /// <returns>An owned connection, or null for a missing profile on a read.</returns>
    /// <exception cref="InvalidDataException">The file fence and journal cannot be reconciled safely.</exception>
    private async ValueTask<SqliteConnection?> OpenProfileAsync(string profile, string path, bool create, CancellationToken token)
    {
        var schema = ReadDocumentSchema(path);
        if (schema == 0 && !create && !DatabaseExists()) return null;
        Prepare(requireExisting: schema == 2);
        var connection = Open(initialize: schema != 2);
        try
        {
            // A v2 process may have stopped between its first durable commit and fence publication.
            if (HasPendingActivation(connection, profile))
            {
                CompleteActivation(connection, profile, path, schema);
                schema = 2;
            }
            if (_taskWorking)
            {
                await PrepareTaskRegistryAsync(connection, profile, path, token).ConfigureAwait(false);
                schema = ReadDocumentSchema(path);
                // Supported rollback invalidates the inventory and rebuilds all v1 fences above.
                // Importing a stray v1 file here could reset a committed revision and erase its receipts.
                if (schema == 1) throw new InvalidDataException("A legacy task document replaced an active journal fence.");
            }
            if (schema == 2) return connection;
            if (HasOrphanedState(connection, profile, missingDocument: schema == 0))
                throw new InvalidDataException("The journal contains committed changes but its knowledge fence is missing.");

            if (schema == 0 && !create)
            {
                connection.Dispose();
                return null;
            }

            var reserved = !_taskWorking && schema == 0 ? CountUnfencedActivations(connection, token) : 0;
            _legacy.CheckMigrationTarget(path, hasDocument: schema == 1, token, reserved);
            var state = await _legacy.ReadForMigrationAsync(path, token).ConfigureAwait(false);
            ImportProfile(connection, profile, state, token);
            _checkpoint?.Invoke("migration_import_committed");
            _legacy.FenceForJournal(path, state.Version, hadDocument: schema == 1, token);
            _checkpoint?.Invoke("migration_fence_published");
            if (_taskWorking) await PrepareTaskRegistryAsync(connection, profile, path, token).ConfigureAwait(false);
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    /// <summary>
    /// Imports one profile before activating its file fence. A new task must have room for its first receipt.
    /// Rebuilding an existing task inventory bypasses this first-write check.
    /// </summary>
    /// <param name="connection">Journal held under the namespace lease.</param>
    /// <param name="profile">Exact profile to activate.</param>
    /// <param name="state">Legacy snapshot or empty initial generation.</param>
    /// <param name="token">Cancels the transaction before commit.</param>
    /// <exception cref="InvalidOperationException">The registry or receipt quota cannot accommodate the import.</exception>
    private void ImportProfile(SqliteConnection connection, string profile, KnowledgeState state, CancellationToken token)
    {
        using var transaction = connection.BeginTransaction();
        // Only an explicit migration can reach here for a new empty task. Until the fence exists,
        // a crash must leave an unallocated identity. A later open reconciles either side of publication.
        if (_taskWorking)
        {
            EnsureReceiptCapacity(connection, transaction, 1);
            var used = RetainedTasks(connection, transaction);
            if (used >= RegistryBudget)
                throw KnowledgeQuotaException.Rejected(KnowledgeResource.RetainedTasks, used, RegistryBudget);
            InvalidateTaskRegistry(connection, transaction);
        }
        ReplaceImportedProfile(connection, transaction, profile, state, token, deferTaskIndex: _taskWorking);
        transaction.Commit();
    }

    /// <summary>Share the import transaction when activating a batch of legacy task profiles.</summary>
    private void ReplaceImportedProfile(SqliteConnection connection, SqliteTransaction transaction, string profile,
        KnowledgeState state, CancellationToken token, bool deferTaskIndex = false)
    {
        foreach (var (key, receipt) in state.Requests)
            if (key != receipt.Key) throw new InvalidDataException("Legacy receipt lookup key does not match its payload.");

        Execute(connection, "DELETE FROM receipts WHERE profile=$p", profile, transaction: transaction);
        Execute(connection, "DELETE FROM states WHERE profile=$p", profile, transaction: transaction);
        EnsureReceiptCapacity(connection, transaction, state.Requests.Count);

        if (!_taskWorking) ReplaceCollections(connection, transaction, profile, state, token);
        var stateJson = SerializeState(BaseState(state));
        Execute(connection, "INSERT INTO states(profile,version,origin,json) VALUES($p,$v,$v,$j)", profile, state.Version, stateJson, transaction: transaction);
        if (_taskWorking && !deferTaskIndex) IndexTaskState(connection, transaction, profile, state);
        foreach (var receipt in state.Requests.Values) InsertReceipt(connection, profile, receipt, transaction);
        token.ThrowIfCancellationRequested();
    }

    /// <summary>Protects journal writes and imported history if a profile document goes missing or is reverted.</summary>
    private static bool HasOrphanedState(SqliteConnection connection, string profile, bool missingDocument)
    {
        var sql = missingDocument
            ? "SELECT 1 FROM states WHERE profile=$p AND version<>0"
            : "SELECT 1 FROM states WHERE profile=$p AND version<>origin";
        using var command = Command(connection, sql, profile);
        return command.ExecuteScalar() is not null;
    }

    /// <summary>Inspects a fenced profile without importing or creating its state.</summary>
    public async Task<KnowledgeJournalStatus?> ReadStatusAsync(string profileKey, CancellationToken token = default)
    {
        var path = _legacy.PrepareMigrationLease(profileKey);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (ReadDocumentSchema(path) != 2) return null;
            if (_taskWorking) return ReadTaskStatus(profileKey, path);
            using var connection = OpenTaskDatabase() ?? throw new InvalidDataException("The knowledge journal is missing.");
            using var schema = Command(connection, "PRAGMA user_version");
            var version = Convert.ToInt32(schema.ExecuteScalar());
            if (version is not (2 or 3)) throw new InvalidDataException("Unsupported knowledge schema.");
            var state = ReadState(connection, profileKey);
            using var profileCount = Command(connection, "SELECT count(*) FROM receipts WHERE profile=$p", profileKey);
            using var total = Command(connection, version == 3 ? "SELECT n FROM receipt_total" : "SELECT count(*) FROM receipts");
            return new(state.Version, Convert.ToInt32(profileCount.ExecuteScalar()), Convert.ToInt32(total.ExecuteScalar()));
        }
        finally { _gate.Release(); }
    }

    /// <summary>Rollback is allowed only before any accepted journal mutation; otherwise restore/export needs an explicit operator workflow.</summary>
    public async Task RollbackBeforeWritesAsync(string profileKey, CancellationToken token = default)
    {
        var path = _legacy.PrepareMigrationLease(profileKey);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (ReadDocumentSchema(path) != 2) throw new InvalidOperationException("journal_migration_required");
            Prepare(requireExisting: true);
            using var connection = Open();
            if (_taskWorking) await PrepareTaskRegistryAsync(connection, profileKey, path, token).ConfigureAwait(false);
            using var command = Command(connection, "SELECT version=origin FROM states WHERE profile=$p", profileKey);
            if (Convert.ToInt64(command.ExecuteScalar()) != 1) throw new InvalidOperationException("journal_rollback_has_new_writes");
            if (!_taskWorking && HasIntents(connection))
            {
                // A deferred classification is durable even when no mutation advanced the profile version.
                using var pending = Command(connection, "SELECT 1 FROM pending_intents WHERE profile=$p LIMIT 1", profileKey);
                if (pending.ExecuteScalar() is not null) throw new InvalidOperationException("journal_rollback_has_new_writes");
            }
            if (_taskWorking) InvalidateTaskRegistry(connection);
            _legacy.RestoreBeforeJournalWrites(path, token);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Reads the active generation and keeps receipts in the ledger. Reading an unknown profile creates no partition.</summary>
    public async Task<KnowledgeState> ReadAsync(string profileKey, CancellationToken cancellationToken)
    {
        var path = _legacy.PrepareMigrationLease(profileKey);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenProfileAsync(profileKey, path, create: false, cancellationToken).ConfigureAwait(false);
            if (connection is null) return new();
            var state = ReadState(connection, profileKey);
            if (!_taskWorking) LoadCollections(connection, profileKey, state, null, cancellationToken);
            return state;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Atomically CAS-publishes one aggregate and its one request receipt; stale writers retry without losing history.</summary>
    public async Task<bool> CompareExchangeAsync(string profileKey, long expectedVersion, KnowledgeState replacement,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        if (expectedVersion < 0 || expectedVersion == long.MaxValue || replacement.Version != expectedVersion + 1 || replacement.Requests is null || replacement.Requests.Count != 1)
            throw new ArgumentException("A journal mutation must advance one version and contain one receipt.");
        using var receipts = replacement.Requests.Values.GetEnumerator();
        receipts.MoveNext();
        var receipt = receipts.Current;
        var path = _legacy.PrepareMigrationLease(profileKey);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenProfileAsync(profileKey, path, create: false, cancellationToken).ConfigureAwait(false);
            if (connection is null)
            {
                if (expectedVersion != 0) return false;
                var first = SerializeState(BaseState(replacement), committedBytes: 0);
                await CommitFirstMutationAsync(profileKey, path, replacement, first, receipt, cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }

            using var transaction = connection.BeginTransaction();
            var current = ReadState(connection, profileKey, out var committedBytes, transaction);
            if (current.Version != expectedVersion) return false;
            var stateJson = SerializeState(BaseState(replacement), committedBytes);
            if (_taskWorking)
                await EnsureTaskAdmissionAsync(path, current, replacement, connection, transaction, cancellationToken)
                    .ConfigureAwait(false);

            using var duplicate = Command(connection, "SELECT 1 FROM receipts WHERE profile=$p AND key=$k", profileKey, key: receipt.Key, transaction: transaction);
            if (duplicate.ExecuteScalar() is not null) return false;
            EnsureReceiptCapacity(connection, transaction, 1);
            Execute(connection, "UPDATE states SET version=$v,json=$j WHERE profile=$p", profileKey, replacement.Version, stateJson, transaction: transaction);
            if (_taskWorking) IndexTaskState(connection, transaction, profileKey, replacement);
            else ReplaceCollections(connection, transaction, profileKey, replacement, cancellationToken);
            InsertReceipt(connection, profileKey, receipt, transaction);
            CommitMutation(transaction, cancellationToken);
            return true;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Report the namespace count observed in the transaction, including partial headroom during imports.</summary>
    private void EnsureReceiptCapacity(SqliteConnection connection, SqliteTransaction transaction, int incoming)
    {
        using var capacity = Command(connection, "SELECT n FROM receipt_total", transaction: transaction);
        var used = Convert.ToInt64(capacity.ExecuteScalar());
        if (used + incoming <= MaximumRequests) return;
        var resource = _taskWorking ? KnowledgeResource.TaskRequests : KnowledgeResource.KnowledgeRequests;
        throw KnowledgeQuotaException.Rejected(resource, used, MaximumRequests);
    }

    /// <summary>Looks up the complete retained receipt, including requests older than the original 4096-entry bound.</summary>
    public async Task<KnowledgeRequestReceipt?> ReadRequestAsync(string profileKey, string requestKey, CancellationToken cancellationToken)
    {
        var path = _legacy.PrepareMigrationLease(profileKey);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenProfileAsync(profileKey, path, create: false, cancellationToken).ConfigureAwait(false);
            if (connection is null) return null;
            using var command = Command(connection, "SELECT json FROM receipts WHERE profile=$p AND key=$k", profileKey, key: requestKey);
            return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<KnowledgeRequestReceipt>(json)
                ?? throw new InvalidDataException("Invalid replay receipt.") : null;
        }
        finally { _gate.Release(); }
    }

    public async Task<int> CountRequestsAsync(string profileKey, CancellationToken cancellationToken)
        => await CountRequestsCoreAsync(profileKey, false, cancellationToken).ConfigureAwait(false);

    /// <summary>Reports the same namespace-wide receipt count that the transactional capacity gate enforces.</summary>
    public async Task<int> CountNamespaceRequestsAsync(string profileKey, CancellationToken cancellationToken)
        => await CountRequestsCoreAsync(profileKey, true, cancellationToken).ConfigureAwait(false);

    private async Task<int> CountRequestsCoreAsync(string profileKey, bool entireNamespace, CancellationToken cancellationToken)
    {
        var path = _legacy.PrepareMigrationLease(profileKey);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var connection = await OpenProfileAsync(profileKey, path, create: false, cancellationToken).ConfigureAwait(false)
                ?? (entireNamespace && DatabaseExists() ? Open() : null);
            if (connection is null) return 0;
            using var command = Command(connection, entireNamespace ? "SELECT n FROM receipt_total" : "SELECT count(*) FROM receipts WHERE profile=$p", entireNamespace ? null : profileKey);
            return Convert.ToInt32(command.ExecuteScalar());
        }
        finally { _gate.Release(); }
    }

    /// <summary>Opens a private DELETE-journal database so a namespace lease is also a complete backup snapshot boundary.</summary>
    private SqliteConnection Open(bool initialize = false)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            connection.Open();
            using (var pageSize = connection.CreateCommand())
            {
                pageSize.CommandText = $"PRAGMA page_size={DatabasePageSize}; PRAGMA page_size;";
                if (Convert.ToInt64(pageSize.ExecuteScalar()) != DatabasePageSize) throw new InvalidDataException("Unsupported journal page size.");
            }
            Execute(connection, JournalPragmas);
            using var schema = Command(connection, "PRAGMA user_version");
            var schemaVersion = Convert.ToInt32(schema.ExecuteScalar());
            if (schemaVersion is not (0 or 2 or 3)) throw new InvalidDataException("Unsupported journal schema.");
            if (schemaVersion == 0)
            {
                if (!initialize) throw new InvalidDataException("A fenced knowledge journal has no schema.");
                using var tables = Command(connection, "SELECT count(*) FROM sqlite_master");
                if (Convert.ToInt64(tables.ExecuteScalar()) != 0) throw new InvalidDataException("Unrecognized journal database.");
                // Schema and schema-version commit together; an interrupted first open leaves an empty retryable database.
                using var transaction = connection.BeginTransaction();
                Execute(connection, """
                    CREATE TABLE states(profile TEXT PRIMARY KEY,version INTEGER NOT NULL,origin INTEGER NOT NULL,json TEXT NOT NULL);
                    CREATE TABLE receipts(profile TEXT NOT NULL,key TEXT NOT NULL,json TEXT NOT NULL,PRIMARY KEY(profile,key)) WITHOUT ROWID;
                    PRAGMA user_version=2;
                    """, transaction: transaction);
                transaction.Commit();
            }
            if (schemaVersion != 3) UpgradeJournal(connection);
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    /// <summary>Rejects linked database files and keeps the directory and database private before SQLite opens them.</summary>
    private void Prepare(bool requireExisting)
    {
        foreach (var path in new[] { Path.GetDirectoryName(_directory)!, _directory, _database, _database + "-journal", _database + "-wal", _database + "-shm" })
            if (new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null)
                throw new IOException("Journal paths cannot be symbolic links.");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(_directory);
        else Directory.CreateDirectory(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (!DatabaseExists())
        {
            if (requireExisting) throw new InvalidDataException("The fenced knowledge journal database is missing.");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var unused = new FileStream(_database, options);
        }
        if (new FileInfo(_database).Length > MaximumDatabaseBytes) throw new InvalidDataException("Journal database exceeds its byte limit.");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_database, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>Distinguishes a genuinely absent database from permission and I/O errors.</summary>
    private bool DatabaseExists()
    {
        try { _ = File.GetAttributes(_database); return true; }
        catch (FileNotFoundException) { return false; }
    }

    /// <summary>Recognizes the legacy document and journal fence without treating unreadable files as missing.</summary>
    private int ReadDocumentSchema(string path)
    {
        using var stream = _legacy.OpenMigrationDocument(path);
        if (stream is null) return 0;
        if (stream.Length > MaximumStateBytes) throw new InvalidDataException("Oversized knowledge document.");
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid knowledge document.");
        if (!root.TryGetProperty("SchemaVersion", out var value)) return 1;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var schema) || schema is not (1 or 2))
            throw new InvalidDataException("Unsupported knowledge schema.");
        return schema;
    }

    /// <summary>Bounds state bytes independently of the durable receipt table; existing domain collection caps still apply.</summary>
    private string SerializeState(KnowledgeState state, long? committedBytes = null)
    {
        _legacy.ValidateJournalAggregate(state);
        var json = JsonSerializer.Serialize(state with { Requests = new(StringComparer.Ordinal) });
        if (System.Text.Encoding.UTF8.GetByteCount(json) > MaximumStateBytes)
        {
            // An oversized stored or imported document is invalid. An oversized user mutation is a quota refusal.
            if (committedBytes is null) throw new InvalidDataException("Journal aggregate is too large.");
            var kind = _taskWorking ? KnowledgeDocumentKind.Task : KnowledgeDocumentKind.Profile;
            throw new KnowledgeDocumentCapacityException(kind, committedBytes.Value, MaximumStateBytes);
        }
        return json;
    }

    /// <summary>Checks both SQL and JSON versions plus aggregate bounds before exposing a persisted generation.</summary>
    private KnowledgeState ReadState(SqliteConnection connection, string profile, SqliteTransaction? transaction = null) =>
        ReadState(connection, profile, out _, transaction);

    /// <summary>Reuse the SQLite byte-length check to report the committed size under the mutation lease.</summary>
    private KnowledgeState ReadState(SqliteConnection connection, string profile, out long committedBytes, SqliteTransaction? transaction = null)
    {
        using var command = Command(connection, "SELECT version,length(cast(json AS BLOB)),json FROM states WHERE profile=$p", profile, transaction: transaction);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidDataException("Migrated journal aggregate is unavailable.");
        committedBytes = reader.GetInt64(1);
        if (committedBytes > MaximumStateBytes) throw new InvalidDataException("Oversized journal aggregate.");
        var state = JsonSerializer.Deserialize<KnowledgeState>(reader.GetString(2)) ?? throw new InvalidDataException("Invalid journal aggregate.");
        _legacy.ValidateJournalAggregate(state);
        if (state.Version != reader.GetInt64(0) || state.Requests.Count != 0) throw new InvalidDataException("Journal aggregate version or receipt layout is invalid.");
        return state;
    }

    private static void InsertReceipt(SqliteConnection connection, string profile, KnowledgeRequestReceipt receipt, SqliteTransaction transaction) =>
        Execute(connection, "INSERT INTO receipts(profile,key,json) VALUES($p,$k,$j)", profile, json: JsonSerializer.Serialize(receipt), key: receipt.Key, transaction: transaction);

    /// <summary>Binds all data as SQLite parameters; SQL strings are fixed internal statements.</summary>
    private static SqliteCommand Command(SqliteConnection connection, string sql, string? profile = null,
        long version = 0, string? json = null, string? key = null, SqliteTransaction? transaction = null)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        if (profile is not null) command.Parameters.AddWithValue("$p", profile);
        if (sql.Contains("$v", StringComparison.Ordinal)) command.Parameters.AddWithValue("$v", version);
        if (json is not null) command.Parameters.AddWithValue("$j", json);
        if (key is not null) command.Parameters.AddWithValue("$k", key);
        return command;
    }

    private static void Execute(SqliteConnection connection, string sql, string? profile = null,
        long version = 0, string? json = null, string? key = null, SqliteTransaction? transaction = null)
    {
        using var command = Command(connection, sql, profile, version, json, key, transaction);
        command.ExecuteNonQuery();
    }
}

/// <summary>Operator view of a fenced profile and its namespace's durable replay count.</summary>
public sealed record KnowledgeJournalStatus(long Version, int ProfileReceipts, int NamespaceReceipts);
