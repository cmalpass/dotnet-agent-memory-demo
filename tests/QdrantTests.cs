public class QdrantTests
{
    private static float[] Vector() { var v = new float[768]; v[0] = 1; return v; }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RecoveryCommandDoesNotConsumeAnotherSessionsPendingDeletion()
    {
        string host = Environment.GetEnvironmentVariable("QDRANT_TEST_HOST")
            ?? throw new InvalidOperationException("Set QDRANT_TEST_HOST to run the Qdrant integration test.");
        string path = Path.Combine(Path.GetTempPath(), "recovery-cli-" + Guid.NewGuid().ToString("N") + ".db");
        string first = "forget_test_" + Guid.NewGuid().ToString("N");
        string second = "forget_test_" + Guid.NewGuid().ToString("N");
        string wrong = "forget_test_" + Guid.NewGuid().ToString("N");
        async Task<int> Run(string command, string collection)
        {
            var start = new System.Diagnostics.ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            start.ArgumentList.Add(typeof(Replay).Assembly.Location);
            start.ArgumentList.Add(command);
            start.ArgumentList.Add(collection);
            start.Environment["SESSION_DB"] = path;
            start.Environment["QDRANT_HOST"] = host;
            using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("Could not start probe.");
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            await Task.WhenAll(stdout, stderr);
            return process.ExitCode;
        }

        try
        {
            Assert.Equal(0, await Run("forget-fail", first));
            // The probe's failure assertion permits one pending entry, so create the
            // second pending entry directly through the same coordinator contract.
            var conversations = new ConversationStore(path);
            await conversations.CreateAsync("forget-test", second, [new("event-1", "user", "private fact"), new("event-2", "user", "ordinary fact")]);
            var snapshot = (await conversations.ReadAsync("forget-test", second))!;
            Assert.True(await conversations.TryUpdateAsync(snapshot with { Summary = new("private fact; ordinary fact", ["event-1", "event-2"]) }, snapshot.Version));
            using var secondStore = new MemoryStore(host, 6334, second, conversations);
            await secondStore.InitializeAsync();
            var forgottenId = Guid.Parse("22222222-2222-2222-2222-222222222222");
            var canaryId = Guid.Parse("33333333-3333-3333-3333-333333333333");
            await secondStore.SaveAsync(new MemoryRecord { Id = forgottenId, Owner = "forget-test", Text = "private fact", Vector = Vector() });
            await secondStore.SaveAsync(new MemoryRecord { Id = canaryId, Owner = "forget-test", Text = "surviving canary", Vector = Vector() });
            var failing = new ForgetCoordinator(conversations, (_, _) => Task.FromException(new IOException("simulated outage")));
            await Assert.ThrowsAsync<IOException>(() => failing.ForgetAsync(new("forget-test", second, "event-1", second, forgottenId)));

            Assert.NotEqual(0, await Run("forget-recover", wrong));
            Assert.Equal(2, (await conversations.ListPendingForgetsAsync("forget-test")).Count);
            Assert.Equal(0, await Run("forget-recover", first));
            Assert.Single(await conversations.ListPendingForgetsAsync("forget-test"));
            Assert.Equal(0, await Run("forget-recover", second));
            Assert.Empty(await conversations.ListPendingForgetsAsync("forget-test"));
        }
        finally
        {
            foreach (string name in new[] { first, second, wrong })
            {
                using var cleanup = new MemoryStore(host, 6334, name);
                await cleanup.DeleteCollectionAsync();
            }
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RejectedLegacyCorrectionDoesNotReserveAnotherOwnersId()
    {
        string host = Environment.GetEnvironmentVariable("QDRANT_TEST_HOST")!;
        string name = "test_" + Guid.NewGuid().ToString("N");
        string db = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var conversations = new ConversationStore(db);
        await conversations.InitializeAsync();
        using var legacy = new MemoryStore(host, 6334, name);
        await legacy.InitializeAsync();
        Guid id = Guid.NewGuid();
        await legacy.SaveAsync(new MemoryRecord { Id = id, Owner = "alice", Text = "old", Vector = Vector() });
        using var guarded = new MemoryStore(host, 6334, name, conversations);
        await Assert.ThrowsAsync<InvalidOperationException>(() => guarded.SaveAsync(
            new MemoryRecord { Id = id, Owner = "bob", Text = "wrong", Vector = Vector() }, expectedRevision: 0));
        await guarded.SaveAsync(new MemoryRecord { Id = id, Owner = "alice", Text = "corrected", Vector = Vector() }, expectedRevision: 0);
        Assert.Equal("corrected", (await guarded.GetAsync("alice", id))?.Text);
        await guarded.DeleteCollectionAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ExistingConflictingReservationFailsClosedUntilOfflineRemediation()
    {
        string host = Environment.GetEnvironmentVariable("QDRANT_TEST_HOST")
            ?? throw new InvalidOperationException("Set QDRANT_TEST_HOST to run the Qdrant integration test.");
        string name = "test_" + Guid.NewGuid().ToString("N");
        string db = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var conversations = new ConversationStore(db);
        await conversations.InitializeAsync();
        using var legacy = new MemoryStore(host, 6334, name);
        await legacy.InitializeAsync();
        var id = Guid.NewGuid();
        try
        {
            await legacy.SaveAsync(new MemoryRecord { Id = id, Owner = "alice", Text = "old", Vector = Vector() });
            Assert.True(await conversations.ReserveMemoryIdAsync("bob", name, id));
            using var guarded = new MemoryStore(host, 6334, name, conversations);
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => guarded.SaveAsync(
                new MemoryRecord { Id = id, Owner = "alice", Text = "corrected", Vector = Vector() }, expectedRevision: 0));
            Assert.Contains("remediation", exception.Message);
            Assert.Equal("old", (await legacy.GetAsync("alice", id))?.Text);
            Assert.True(await conversations.ReserveMemoryIdAsync("bob", name, id));
        }
        finally
        {
            await legacy.DeleteCollectionAsync();
            if (File.Exists(db)) File.Delete(db);
        }
    }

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
            Assert.Equal("Alice memory", (await first.GetAsync("alice", aliceId))?.Text);
            Assert.Null(await first.GetAsync("bob", aliceId));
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
        await store.SaveAsync(new MemoryRecord { Id = id, Owner = "alice", Text = "Send alerts to operations.", Source = "turn-2", Vector = Vector() }, expectedRevision: 0);

        var found = await store.SearchAsync("alice", Vector());
        Assert.Single(found);
        Assert.Equal("Send alerts to operations.", found[0].Text);
        Assert.Equal("turn-2", found[0].Source);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task FailedForgetBlocksSearchAndRecoversAfterReopen()
    {
        string host = Environment.GetEnvironmentVariable("QDRANT_TEST_HOST")
            ?? throw new InvalidOperationException("Set QDRANT_TEST_HOST to run the Qdrant integration test.");
        string path = Path.Combine(Path.GetTempPath(), "forget-test-" + Guid.NewGuid().ToString("N") + ".db");
        string collection = "test_" + Guid.NewGuid().ToString("N");
        try
        {
            var conversations = new ConversationStore(path);
            await conversations.InitializeAsync();
            await conversations.CreateAsync("alice", "one", [new("e1", "user", "private fact")]);
            var snapshot = (await conversations.ReadAsync("alice", "one"))!;
            Assert.True(await conversations.TryUpdateAsync(snapshot with { Summary = new("private fact", ["e1"]) }, snapshot.Version));
            var memoryId = Guid.NewGuid();
            using var memory = new MemoryStore(host, 6334, collection, conversations);
            await memory.InitializeAsync();
            await memory.SaveAsync(new MemoryRecord { Id = memoryId, Owner = "alice", Text = "private fact", Source = "one:e1", Vector = Vector() });
            var request = new PendingForget("alice", "one", "e1", collection, memoryId);
            var failing = new ForgetCoordinator(conversations, (_, _) => throw new IOException("simulated outage"));
            await Assert.ThrowsAsync<IOException>(() => failing.ForgetAsync(request));
            await Assert.ThrowsAsync<InvalidOperationException>(() => memory.SearchAsync("alice", Vector()));

            var reopened = new ConversationStore(path);
            var recovered = new ForgetCoordinator(reopened, (pending, token) => memory.DeleteAsync(pending.Owner, pending.MemoryId, token));
            await recovered.RetryPendingAsync("alice");
            Assert.Empty(await memory.SearchAsync("alice", Vector()));
            Assert.Null(await memory.GetAsync("alice", memoryId));
            using var independentStore = new MemoryStore(host, 6334, collection);
            Assert.Null(await independentStore.GetAsync("alice", memoryId));
            var after = (await reopened.ReadAsync("alice", "one"))!;
            Assert.Empty(after.Events);
            Assert.Null(after.Summary);
            Assert.Empty(await reopened.ListPendingForgetsAsync("alice"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => memory.SaveAsync(new MemoryRecord
            {
                Id = memoryId, Owner = "alice", Text = "private fact", Source = "one:e1", Vector = Vector()
            }));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                reopened.TryUpdateAsync(after with { Events = [new("e1", "user", "private fact")] }, after.Version));
            await memory.DeleteCollectionAsync();
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ConcurrentOwnersCannotReserveSameMemoryId()
    {
        string host = Environment.GetEnvironmentVariable("QDRANT_TEST_HOST")
            ?? throw new InvalidOperationException("Set QDRANT_TEST_HOST to run the Qdrant integration test.");
        string path = Path.Combine(Path.GetTempPath(), "owner-test-" + Guid.NewGuid().ToString("N") + ".db");
        string collection = "test_" + Guid.NewGuid().ToString("N");
        try
        {
            var conversations = new ConversationStore(path);
            await conversations.InitializeAsync();
            using var memory = new MemoryStore(host, 6334, collection, conversations);
            await memory.InitializeAsync();
            var id = Guid.NewGuid();
            async Task<bool> Save(string owner)
            {
                try
                {
                    await memory.SaveAsync(new MemoryRecord { Id = id, Owner = owner, Text = owner, Vector = Vector() });
                    return true;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }
            bool[] results = await Task.WhenAll(Task.Run(() => Save("alice")), Task.Run(() => Save("bob")));
            Assert.Single(results, result => result);
            Assert.Equal(1, (await memory.SearchAsync("alice", Vector())).Count + (await memory.SearchAsync("bob", Vector())).Count);
            await memory.DeleteCollectionAsync();
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ConcurrentCorrectionsRejectStaleWriteAndRetryIsIdempotent()
    {
        string host = Environment.GetEnvironmentVariable("QDRANT_TEST_HOST")
            ?? throw new InvalidOperationException("Set QDRANT_TEST_HOST to run the Qdrant integration test.");
        string collection = "test_" + Guid.NewGuid().ToString("N");
        using var store = new MemoryStore(host, 6334, collection);
        await store.InitializeAsync();
        var id = Guid.NewGuid();
        await store.SaveAsync(new MemoryRecord { Id = id, Owner = "alice", Text = "old", Vector = Vector() });
        var first = new MemoryRecord { Id = id, Owner = "alice", Text = "first", Vector = Vector() };
        var second = new MemoryRecord { Id = id, Owner = "alice", Text = "second", Vector = Vector() };
        async Task<bool> TryUpdate(MemoryRecord memory)
        {
            try { await store.SaveAsync(memory, expectedRevision: 0); return true; }
            catch (InvalidOperationException) { return false; }
        }
        bool[] outcomes = await Task.WhenAll(Task.Run(() => TryUpdate(first)), Task.Run(() => TryUpdate(second)));
        Assert.Single(outcomes, result => result);
        MemoryRecord winner = outcomes[0] ? first : second;
        MemoryRecord loser = outcomes[0] ? second : first;
        await store.SaveAsync(winner, expectedRevision: 0);
        var reusedOperation = new MemoryRecord
        {
            Id = winner.Id, Owner = winner.Owner, Text = "different content",
            Source = winner.Source, Vector = winner.Vector, OperationId = winner.OperationId
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(reusedOperation, expectedRevision: 0));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(loser, expectedRevision: 0));
        var found = await store.SearchAsync("alice", Vector());
        Assert.Single(found);
        Assert.Equal(winner.Text, found[0].Text);
        Assert.Equal(1, found[0].Revision);
        await store.DeleteAsync("alice", id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(winner, expectedRevision: 0));
        Assert.Empty(await store.SearchAsync("alice", Vector()));
        await store.DeleteCollectionAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CorrectionCanUpdateLegacyRecordWithoutRevision()
    {
        string host = Environment.GetEnvironmentVariable("QDRANT_TEST_HOST")
            ?? throw new InvalidOperationException("Set QDRANT_TEST_HOST to run the Qdrant integration test.");
        string collection = "test_" + Guid.NewGuid().ToString("N");
        using var store = new MemoryStore(host, 6334, collection);
        await store.InitializeAsync();
        using var client = new Qdrant.Client.QdrantClient(host, 6334);
        var id = Guid.NewGuid();
        await client.UpsertAsync(collection,
        [
            new Qdrant.Client.Grpc.PointStruct
            {
                Id = id, Vectors = Vector(),
                Payload = { ["Owner"] = "alice", ["Text"] = "legacy", ["Source"] = "turn-1" }
            }
        ], wait: true);
        await store.SaveAsync(new MemoryRecord { Id = id, Owner = "alice", Text = "corrected", Source = "turn-2", Vector = Vector() }, expectedRevision: 0);
        var found = await store.SearchAsync("alice", Vector());
        Assert.Single(found);
        Assert.Equal("corrected", found[0].Text);
        Assert.Equal(1, found[0].Revision);
        await store.DeleteCollectionAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OwnerCannotOverwriteAnotherOwnersExistingPoint()
    {
        string host = Environment.GetEnvironmentVariable("QDRANT_TEST_HOST")
            ?? throw new InvalidOperationException("Set QDRANT_TEST_HOST to run the Qdrant integration test.");
        string collection = "test_" + Guid.NewGuid().ToString("N");
        using var store = new MemoryStore(host, 6334, collection);
        await store.InitializeAsync();
        var id = Guid.NewGuid();
        await store.SaveAsync(new MemoryRecord { Id = id, Owner = "alice", Text = "Alice memory", Vector = Vector() });
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(
            new MemoryRecord { Id = id, Owner = "bob", Text = "Bob overwrite", Vector = Vector() }, expectedRevision: 0));
        Assert.Equal("Alice memory", Assert.Single(await store.SearchAsync("alice", Vector())).Text);
        Assert.Empty(await store.SearchAsync("bob", Vector()));
        await store.DeleteCollectionAsync();
    }
}
