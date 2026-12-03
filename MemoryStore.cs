using CommunityToolkit.VectorData.Qdrant;
using Microsoft.Extensions.VectorData;
using Qdrant.Client;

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

    public MemoryStore(string host, int port, string collectionName)
    {
        client = new QdrantClient(host, port);
        store = new QdrantVectorStore(client, ownsClient: false);
        collection = store.GetCollection<Guid, MemoryRecord>(collectionName);
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        collection.EnsureCollectionExistsAsync(cancellationToken);

    public Task SaveAsync(MemoryRecord memory, CancellationToken cancellationToken = default) =>
        collection.UpsertAsync(memory, cancellationToken);

    public async Task<IReadOnlyList<MemoryRecord>> SearchAsync(string owner, ReadOnlyMemory<float> vector, CancellationToken cancellationToken = default)
    {
        var options = new VectorSearchOptions<MemoryRecord> { Filter = memory => memory.Owner == owner };
        var found = new List<MemoryRecord>();
        await foreach (var result in collection.SearchAsync(vector, 3, options, cancellationToken))
        {
            found.Add(result.Record);
        }
        return found;
    }

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default) => collection.DeleteAsync(id, cancellationToken);

    public Task DeleteCollectionAsync(CancellationToken cancellationToken = default) =>
        collection.EnsureCollectionDeletedAsync(cancellationToken);

    public void Dispose()
    {
        store.Dispose();
        client.Dispose();
    }
}
