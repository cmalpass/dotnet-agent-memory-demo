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

    public async Task SaveAsync(MemoryRecord memory, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(memory.Owner);
        await ThrowIfForgottenAsync(memory, cancellationToken);
        if (conversations is not null &&
            !await conversations.ReserveMemoryIdAsync(memory.Owner, collectionName, memory.Id, cancellationToken))
            throw new InvalidOperationException("The memory ID is reserved for another owner.");
        await collection.UpsertAsync(memory, cancellationToken);
        if (conversations is not null &&
            (await conversations.ListForgottenMemoriesAsync(memory.Owner, collectionName, cancellationToken)).Contains(memory.Id))
        {
            await DeleteAsync(memory.Owner, memory.Id, cancellationToken);
            throw new InvalidOperationException("A forgotten memory cannot be restored.");
        }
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
