using CommunityToolkit.VectorData.Qdrant;
using Microsoft.Extensions.VectorData;
using Qdrant.Client;
using Qdrant.Client.Grpc;
using Grpc.Core;
using System.Security.Cryptography;
using System.Text.Json;
using static Qdrant.Client.Grpc.Conditions;

public sealed class MemoryRecord
{
    [VectorStoreKey] public Guid Id { get; set; }
    [VectorStoreData(IsIndexed = true)] public string Owner { get; set; } = "";
    [VectorStoreData] public string Text { get; set; } = "";
    [VectorStoreData] public string Source { get; set; } = "";
    [VectorStoreData(IsIndexed = true)] public long Revision { get; set; }
    [VectorStoreData] public string OperationId { get; set; } = Guid.NewGuid().ToString("N");
    [VectorStoreData] public string Fingerprint { get; set; } = "";
    [VectorStoreVector(768)] public ReadOnlyMemory<float> Vector { get; set; }
}

public sealed class MemoryStore : IDisposable
{
    private readonly QdrantClient client;
    private readonly QdrantVectorStore store;
    private readonly VectorStoreCollection<Guid, MemoryRecord> collection;
    private readonly string collectionName;
    private readonly ConversationStore? conversations;

    public MemoryStore(string host, int port, string collectionName, ConversationStore? conversations = null)
    {
        this.collectionName = collectionName;
        this.conversations = conversations;
        client = new QdrantClient(host, port);
        store = new QdrantVectorStore(client, ownsClient: false);
        collection = store.GetCollection<Guid, MemoryRecord>(collectionName);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await collection.EnsureCollectionExistsAsync(cancellationToken);
                return;
            }
            catch (VectorStoreException exception) when (
                attempt < 20 && exception.InnerException is RpcException rpc &&
                (rpc.StatusCode == StatusCode.Unavailable ||
                 (rpc.StatusCode == StatusCode.Internal && rpc.Status.DebugException is HttpRequestException)))
            {
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
        }
    }

    public async Task<long> SaveAsync(MemoryRecord memory, long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(memory.Owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(memory.OperationId);
        if (expectedRevision < 0) throw new ArgumentOutOfRangeException(nameof(expectedRevision));
        await ThrowIfForgottenAsync(memory, cancellationToken);
        // Reconcile pre-existing points before reserving IDs in the local registry.
        // External writers must be coordinated separately, as described in the README.
        if (conversations is not null)
        {
            MemoryRecord? existing = await collection.GetAsync(memory.Id, cancellationToken: cancellationToken);
            if (existing is not null && existing.Owner != memory.Owner)
                throw new InvalidOperationException("The memory belongs to another owner.");
            if (expectedRevision.HasValue && existing is null)
                throw new InvalidOperationException("The memory does not exist.");
        }
        if (conversations is not null &&
            !await conversations.ReserveMemoryIdAsync(memory.Owner, collectionName, memory.Id, cancellationToken))
            throw new InvalidOperationException("The memory ID is reserved for another owner. If this is a legacy reservation conflict, stop writers and follow the README remediation procedure.");
        long nextRevision = expectedRevision.HasValue ? checked(expectedRevision.Value + 1) : 0;
        string fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            memory.Owner,
            memory.Text,
            memory.Source,
            Vector = memory.Vector.ToArray()
        })));
        var point = new PointStruct
        {
            Id = memory.Id,
            Vectors = memory.Vector.ToArray(),
            Payload =
            {
                ["Owner"] = memory.Owner,
                ["Text"] = memory.Text,
                ["Source"] = memory.Source,
                ["Revision"] = nextRevision,
                ["OperationId"] = memory.OperationId,
                ["Fingerprint"] = fingerprint
            }
        };
        var request = new UpsertPoints
        {
            CollectionName = collectionName,
            Wait = true,
            UpdateMode = expectedRevision.HasValue ? UpdateMode.UpdateOnly : UpdateMode.InsertOnly,
            Points = { point }
        };
        if (expectedRevision.HasValue)
        {
            Filter revisionFilter = Match("Revision", expectedRevision.Value);
            if (expectedRevision.Value == 0)
                revisionFilter |= IsEmpty("Revision");
            request.UpdateFilter = MatchKeyword("Owner", memory.Owner) & revisionFilter;
        }
        await client.UpsertAsync(request, cancellationToken);
        MemoryRecord? stored = await collection.GetAsync(memory.Id, cancellationToken: cancellationToken);
        if (stored is null || stored.Owner != memory.Owner || stored.OperationId != memory.OperationId ||
            stored.Revision != nextRevision || stored.Fingerprint != fingerprint)
            throw new InvalidOperationException("The memory was changed, deleted, or already exists.");
        if (conversations is not null &&
            (await conversations.ListForgottenMemoriesAsync(memory.Owner, collectionName, cancellationToken)).Contains(memory.Id))
        {
            await DeleteAsync(memory.Owner, memory.Id, cancellationToken);
            throw new InvalidOperationException("A forgotten memory cannot be restored.");
        }
        return nextRevision;
    }

    public async Task<IReadOnlyList<MemoryRecord>> SearchAsync(string owner, ReadOnlyMemory<float> vector, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        await ThrowIfForgetPendingAsync(owner, cancellationToken);
        var options = new VectorSearchOptions<MemoryRecord> { Filter = memory => memory.Owner == owner };
        var found = new List<MemoryRecord>();
        await foreach (var result in collection.SearchAsync(vector, 3, options, cancellationToken))
        {
            found.Add(result.Record);
        }
        await ThrowIfForgetPendingAsync(owner, cancellationToken);
        if (conversations is not null)
        {
            IReadOnlySet<Guid> forgotten = await conversations.ListForgottenMemoriesAsync(owner, collectionName, cancellationToken);
            found.RemoveAll(item => forgotten.Contains(item.Id));
        }
        return found;
    }

    public async Task<MemoryRecord?> GetAsync(string owner, Guid id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        await ThrowIfForgetPendingAsync(owner, cancellationToken);
        MemoryRecord? result = await collection.GetAsync(id, cancellationToken: cancellationToken);
        await ThrowIfForgetPendingAsync(owner, cancellationToken);
        if (result is null || result.Owner != owner) return null;
        if (conversations is not null &&
            (await conversations.ListForgottenMemoriesAsync(owner, collectionName, cancellationToken)).Contains(id))
            return null;
        return result;
    }

    private async Task ThrowIfForgottenAsync(MemoryRecord memory, CancellationToken cancellationToken)
    {
        if (conversations is not null &&
            (await conversations.ListForgottenMemoriesAsync(memory.Owner, collectionName, cancellationToken)).Contains(memory.Id))
            throw new InvalidOperationException("A forgotten memory cannot be restored.");
    }

    private async Task ThrowIfForgetPendingAsync(string owner, CancellationToken cancellationToken)
    {
        if (conversations is not null &&
            (await conversations.ListPendingForgetsAsync(owner, cancellationToken)).Any(item => item.Collection == collectionName))
            throw new InvalidOperationException("Memory search is unavailable while a deletion is pending.");
    }

    public Task DeleteAsync(string owner, Guid id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        return client.DeleteAsync(collectionName, MatchKeyword("Owner", owner) & HasId(id), wait: true, cancellationToken: cancellationToken);
    }

    public Task DeleteCollectionAsync(CancellationToken cancellationToken = default) =>
        collection.EnsureCollectionDeletedAsync(cancellationToken);

    public void Dispose()
    {
        store.Dispose();
        client.Dispose();
    }
}
