using CommunityToolkit.VectorData.Qdrant;
using Microsoft.Extensions.VectorData;
using Qdrant.Client;
using Grpc.Core;
using static Qdrant.Client.Grpc.Conditions;

public sealed class MemoryRecord
{
    [VectorStoreKey] public Guid Id { get; set; }
    [VectorStoreData(IsIndexed = true)] public string Owner { get; set; } = "";
    [VectorStoreData] public string Text { get; set; } = "";
    [VectorStoreData] public string Source { get; set; } = "";
    [VectorStoreVector(768)] public ReadOnlyMemory<float> Vector { get; set; }
}

public sealed class MemoryStore : IDisposable
{
    private readonly QdrantClient client;
    private readonly QdrantVectorStore store;
    private readonly VectorStoreCollection<Guid, MemoryRecord> collection;
    private readonly string collectionName;

    public MemoryStore(string host, int port, string collectionName)
    {
        this.collectionName = collectionName;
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

    public Task SaveAsync(MemoryRecord memory, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(memory.Owner);
        return collection.UpsertAsync(memory, cancellationToken);
    }

    public async Task<IReadOnlyList<MemoryRecord>> SearchAsync(string owner, ReadOnlyMemory<float> vector, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var options = new VectorSearchOptions<MemoryRecord> { Filter = memory => memory.Owner == owner };
        var found = new List<MemoryRecord>();
        await foreach (var result in collection.SearchAsync(vector, 3, options, cancellationToken))
        {
            found.Add(result.Record);
        }
        return found;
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
