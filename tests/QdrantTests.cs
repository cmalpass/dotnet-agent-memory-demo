public class QdrantTests
{
    private static float[] Vector() { var v = new float[768]; v[0] = 1; return v; }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ScopedSearchAndDeletionSurviveReconnect()
    {
        string host = Environment.GetEnvironmentVariable("QDRANT_TEST_HOST")
            ?? throw new InvalidOperationException("Set QDRANT_TEST_HOST to run the Qdrant integration test.");

        string name = "test_" + Guid.NewGuid().ToString("N");
        Guid aliceId = Guid.NewGuid();
        using (var first = new MemoryStore(host, 6334, name))
        {
            await first.InitializeAsync();
            await first.SaveAsync(new MemoryRecord { Id = aliceId, Owner = "alice", Text = "Alice memory", Vector = Vector() });
            await first.SaveAsync(new MemoryRecord { Id = Guid.NewGuid(), Owner = "bob", Text = "Bob memory", Vector = Vector() });
            var alice = await first.SearchAsync("alice", Vector());
            Assert.Single(alice);
            Assert.Equal(aliceId, alice[0].Id);
            Assert.Empty(await first.SearchAsync("nobody", Vector()));
        }
        using (var second = new MemoryStore(host, 6334, name))
        {
            Assert.Single(await second.SearchAsync("alice", Vector()));
            await second.DeleteAsync("bob", aliceId);
            Assert.Single(await second.SearchAsync("alice", Vector()));
            await second.DeleteAsync("alice", aliceId);
            Assert.Empty(await second.SearchAsync("alice", Vector()));
            Assert.Single(await second.SearchAsync("bob", Vector()));
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task BudgetRecordsRetrievedButExcludedMemory()
    {
        string host = Environment.GetEnvironmentVariable("QDRANT_TEST_HOST")
            ?? throw new InvalidOperationException("Set QDRANT_TEST_HOST to run the Qdrant integration test.");
        using var store = new MemoryStore(host, 6334, "test_" + Guid.NewGuid().ToString("N"));
        await store.InitializeAsync();
        var id = Guid.NewGuid();
        await store.SaveAsync(new MemoryRecord
        {
            Id = id, Owner = "alice", Text = new string('x', Replay.ContextCharacterBudget + 1),
            Vector = Vector()
        });
        var item = new ReplayCase("budget", "question", "expected", "alice", "", [], [], Vector());
        ReplayResult result = await Replay.RunAsync(item, "retrieval", store);
        Assert.Contains(id.ToString(), result.RetrievedIds);
        Assert.Empty(result.IncludedIds);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task UpsertReplacesOutdatedPreferenceForSameId()
    {
        string host = Environment.GetEnvironmentVariable("QDRANT_TEST_HOST")
            ?? throw new InvalidOperationException("Set QDRANT_TEST_HOST to run the Qdrant integration test.");
        using var store = new MemoryStore(host, 6334, "test_" + Guid.NewGuid().ToString("N"));
        await store.InitializeAsync();
        var id = Guid.NewGuid();
        await store.SaveAsync(new MemoryRecord { Id = id, Owner = "alice", Text = "Send alerts by email.", Source = "turn-1", Vector = Vector() });
        await store.SaveAsync(new MemoryRecord { Id = id, Owner = "alice", Text = "Send alerts to operations.", Source = "turn-2", Vector = Vector() });

        var found = await store.SearchAsync("alice", Vector());
        Assert.Single(found);
        Assert.Equal("Send alerts to operations.", found[0].Text);
        Assert.Equal("turn-2", found[0].Source);
    }
}
