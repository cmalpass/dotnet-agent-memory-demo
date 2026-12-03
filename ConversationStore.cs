using System.Text.Json;
using Microsoft.Data.Sqlite;

public record ConversationEvent(string Id, string Role, string Text);
public record ConversationSummary(string Text, string[] SourceIds);
public record ConversationSnapshot(string Owner, string SessionId, long Version, ConversationEvent[] Events, ConversationSummary? Summary);
public record PendingForget(string Owner, string SessionId, string EventId, string Collection, Guid MemoryId);

/// <summary>Persists synthetic conversation state with optimistic concurrency.</summary>
public sealed class ConversationStore(string databasePath)
{
    private readonly string connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS conversations (
                owner TEXT NOT NULL,
                session_id TEXT NOT NULL,
                version INTEGER NOT NULL,
                events TEXT NOT NULL,
                summary TEXT,
                PRIMARY KEY (owner, session_id)
            );
            CREATE TABLE IF NOT EXISTS pending_forgets (
                owner TEXT NOT NULL,
                session_id TEXT NOT NULL,
                event_id TEXT NOT NULL,
                collection TEXT NOT NULL,
                memory_id TEXT NOT NULL,
                PRIMARY KEY (owner, session_id, event_id)
            );
            CREATE TABLE IF NOT EXISTS forgotten_events (
                owner TEXT NOT NULL,
                session_id TEXT NOT NULL,
                event_id TEXT NOT NULL,
                collection TEXT NOT NULL,
                memory_id TEXT NOT NULL,
                PRIMARY KEY (owner, session_id, event_id)
            );
            CREATE TABLE IF NOT EXISTS memory_owners (
                collection TEXT NOT NULL,
                memory_id TEXT NOT NULL,
                owner TEXT NOT NULL,
                PRIMARY KEY (collection, memory_id)
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> CreateAsync(string owner, string sessionId, ConversationEvent[] events, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ValidateEvents(events);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR IGNORE INTO conversations(owner, session_id, version, events) VALUES ($owner, $session, 0, $events)";
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$session", sessionId);
        command.Parameters.AddWithValue("$events", JsonSerializer.Serialize(events, JsonOptions));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<ConversationSnapshot?> ReadAsync(string owner, string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT version, events, summary FROM conversations WHERE owner = $owner AND session_id = $session";
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$session", sessionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var events = JsonSerializer.Deserialize<ConversationEvent[]>(reader.GetString(1), JsonOptions) ?? throw new InvalidDataException("Invalid events.");
        var summary = reader.IsDBNull(2) ? null : JsonSerializer.Deserialize<ConversationSummary>(reader.GetString(2), JsonOptions);
        return new(owner, sessionId, reader.GetInt64(0), events, summary);
    }

    public async Task<bool> TryUpdateAsync(ConversationSnapshot snapshot, long expectedVersion, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshot.Owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshot.SessionId);
        ValidateEvents(snapshot.Events);
        ConversationSnapshot? current = await ReadAsync(snapshot.Owner, snapshot.SessionId, cancellationToken);
        if (current is null || current.Version != expectedVersion) return false;
        if (current.Events.Any(item => snapshot.Events.All(updated => updated.Id != item.Id)))
            throw new InvalidOperationException("Remove events through the forget coordinator.");
        var forgotten = await ListForgottenEventsAsync(snapshot.Owner, snapshot.SessionId, cancellationToken);
        if (snapshot.Events.Any(item => forgotten.Contains(item.Id)))
            throw new InvalidOperationException("A forgotten event cannot be restored.");
        if (current.Summary is { } existingSummary && existingSummary.SourceIds.Any(id =>
            !Equals(current.Events.FirstOrDefault(item => item.Id == id),
                    snapshot.Events.FirstOrDefault(item => item.Id == id))))
        {
            snapshot = snapshot with { Summary = null };
        }
        if (snapshot.Summary is { } summary &&
            (string.IsNullOrWhiteSpace(summary.Text) || summary.Text.Length > 4000 || summary.SourceIds.Length == 0 ||
             summary.SourceIds.Distinct(StringComparer.Ordinal).Count() != summary.SourceIds.Length ||
             summary.SourceIds.Any(id => !snapshot.Events.Any(item => item.Id == id))))
            throw new ArgumentException("Summary must have bounded text and unique existing sources.", nameof(snapshot));
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE conversations SET events = $events, summary = $summary, version = version + 1 WHERE owner = $owner AND session_id = $session AND version = $version";
        command.Parameters.AddWithValue("$owner", snapshot.Owner);
        command.Parameters.AddWithValue("$session", snapshot.SessionId);
        command.Parameters.AddWithValue("$version", expectedVersion);
        command.Parameters.AddWithValue("$events", JsonSerializer.Serialize(snapshot.Events, JsonOptions));
        command.Parameters.AddWithValue("$summary", snapshot.Summary is null ? DBNull.Value : JsonSerializer.Serialize(snapshot.Summary, JsonOptions));
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<PendingForget?> GetPendingForgetAsync(string owner, string sessionId, string eventId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT collection, memory_id FROM pending_forgets WHERE owner = $owner AND session_id = $session AND event_id = $event";
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$session", sessionId);
        command.Parameters.AddWithValue("$event", eventId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(owner, sessionId, eventId, reader.GetString(0), Guid.Parse(reader.GetString(1)));
    }

    public async Task<bool> QueueForgetAsync(PendingForget request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.EventId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Collection);
        for (int attempt = 0; attempt < 10; attempt++)
        {
            PendingForget? pending = await GetPendingForgetAsync(request.Owner, request.SessionId, request.EventId, cancellationToken);
            if (pending is not null)
            {
                if (pending != request) throw new InvalidOperationException("A different deletion is already pending for this event.");
                return true;
            }
            ConversationSnapshot? current = await ReadAsync(request.Owner, request.SessionId, cancellationToken);
            if (current is null || !current.Events.Any(item => item.Id == request.EventId)) return false;
            var remaining = current.Events.Where(item => item.Id != request.EventId).ToArray();
            ConversationSummary? summary = current.Summary?.SourceIds.Contains(request.EventId) == true ? null : current.Summary;
            await using var connection = await OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using var update = connection.CreateCommand();
            update.Transaction = (SqliteTransaction)transaction;
            update.CommandText = "UPDATE conversations SET events = $events, summary = $summary, version = version + 1 WHERE owner = $owner AND session_id = $session AND version = $version";
            update.Parameters.AddWithValue("$events", JsonSerializer.Serialize(remaining, JsonOptions));
            update.Parameters.AddWithValue("$summary", summary is null ? DBNull.Value : JsonSerializer.Serialize(summary, JsonOptions));
            update.Parameters.AddWithValue("$owner", request.Owner);
            update.Parameters.AddWithValue("$session", request.SessionId);
            update.Parameters.AddWithValue("$version", current.Version);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                continue;
            }
            await using var insert = connection.CreateCommand();
            insert.Transaction = (SqliteTransaction)transaction;
            insert.CommandText = """
                INSERT INTO forgotten_events(owner, session_id, event_id, collection, memory_id)
                VALUES ($owner, $session, $event, $collection, $memory);
                INSERT INTO pending_forgets(owner, session_id, event_id, collection, memory_id)
                VALUES ($owner, $session, $event, $collection, $memory);
                """;
            insert.Parameters.AddWithValue("$owner", request.Owner);
            insert.Parameters.AddWithValue("$session", request.SessionId);
            insert.Parameters.AddWithValue("$event", request.EventId);
            insert.Parameters.AddWithValue("$collection", request.Collection);
            insert.Parameters.AddWithValue("$memory", request.MemoryId.ToString());
            await insert.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        throw new InvalidOperationException("Conversation changed repeatedly while queuing deletion.");
    }

    public async Task CompleteForgetAsync(PendingForget request, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM pending_forgets WHERE owner = $owner AND session_id = $session AND event_id = $event AND collection = $collection AND memory_id = $memory";
        command.Parameters.AddWithValue("$owner", request.Owner);
        command.Parameters.AddWithValue("$session", request.SessionId);
        command.Parameters.AddWithValue("$event", request.EventId);
        command.Parameters.AddWithValue("$collection", request.Collection);
        command.Parameters.AddWithValue("$memory", request.MemoryId.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PendingForget>> ListPendingForgetsAsync(string owner, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var pending = new List<PendingForget>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT session_id, event_id, collection, memory_id FROM pending_forgets WHERE owner = $owner ORDER BY session_id, event_id";
        command.Parameters.AddWithValue("$owner", owner);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            pending.Add(new(owner, reader.GetString(0), reader.GetString(1), reader.GetString(2), Guid.Parse(reader.GetString(3))));
        return pending;
    }

    public async Task<IReadOnlySet<Guid>> ListForgottenMemoriesAsync(string owner, string collection, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        var ids = new HashSet<Guid>();
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT memory_id FROM forgotten_events WHERE owner = $owner AND collection = $collection";
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$collection", collection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) ids.Add(Guid.Parse(reader.GetString(0)));
        return ids;
    }

    public async Task<bool> ReserveMemoryIdAsync(string owner, string collection, Guid memoryId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(collection);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO memory_owners(collection, memory_id, owner) VALUES ($collection, $memory, $owner)
            ON CONFLICT(collection, memory_id) DO NOTHING;
            SELECT owner FROM memory_owners WHERE collection = $collection AND memory_id = $memory;
            """;
        command.Parameters.AddWithValue("$collection", collection);
        command.Parameters.AddWithValue("$memory", memoryId.ToString());
        command.Parameters.AddWithValue("$owner", owner);
        return string.Equals((string?)await command.ExecuteScalarAsync(cancellationToken), owner, StringComparison.Ordinal);
    }

    private async Task<IReadOnlySet<string>> ListForgottenEventsAsync(string owner, string sessionId, CancellationToken cancellationToken)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT event_id FROM forgotten_events WHERE owner = $owner AND session_id = $session";
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$session", sessionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetString(0));
        return ids;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(connectionString);
        try { await connection.OpenAsync(cancellationToken); return connection; }
        catch { await connection.DisposeAsync(); throw; }
    }

    private static void ValidateEvents(ConversationEvent[] events)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (events.Any(item => item is null || string.IsNullOrWhiteSpace(item.Id) ||
                               string.IsNullOrWhiteSpace(item.Role) || string.IsNullOrWhiteSpace(item.Text)) ||
            events.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != events.Length)
            throw new ArgumentException("Events must have unique IDs, roles, and text.", nameof(events));
    }
}
