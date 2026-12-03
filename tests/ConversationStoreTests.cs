public sealed class ConversationStoreTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), "agent-memory-test-" + Guid.NewGuid().ToString("N") + ".db");

    [Fact]
    public async Task RejectsStaleSummaryAndKeepsLastSuccessfulVersion()
    {
        var store = new ConversationStore(path);
        await store.InitializeAsync();
        await store.CreateAsync("alice", "one", [new("e1", "user", "Do not restart")]);
        var initial = (await store.ReadAsync("alice", "one"))!;
        var first = initial with { Summary = new("Do not restart", ["e1"]) };
        Assert.True(await store.TryUpdateAsync(first, initial.Version));
        Assert.False(await store.TryUpdateAsync(initial with { Summary = new("Outdated", ["e1"]) }, initial.Version));
        var current = (await store.ReadAsync("alice", "one"))!;
        Assert.Equal("Do not restart", current.Summary!.Text);
        Assert.Equal(1, current.Version);
        Assert.Null(await store.ReadAsync("bob", "one"));
    }

    [Fact]
    public async Task DeletingSourceInvalidatesSummaryAndIsIdempotent()
    {
        var store = new ConversationStore(path);
        await store.InitializeAsync();
        await store.CreateAsync("alice", "one", [new("e1", "user", "private fact"), new("e2", "user", "other")]);
        var initial = (await store.ReadAsync("alice", "one"))!;
        Assert.True(await store.TryUpdateAsync(initial with { Summary = new("private fact", ["e1"]) }, initial.Version));
        var coordinator = new ForgetCoordinator(store, (_, _) => Task.CompletedTask);
        var request = new PendingForget("alice", "one", "e1", "memories", Guid.NewGuid());
        Assert.False(await coordinator.ForgetAsync(request with { Owner = "bob" }));
        Assert.True(await coordinator.ForgetAsync(request));
        Assert.False(await coordinator.ForgetAsync(request));
        var current = (await store.ReadAsync("alice", "one"))!;
        Assert.Null(current.Summary);
        Assert.Single(current.Events);
        Assert.Equal("e2", current.Events[0].Id);
    }

    [Fact]
    public async Task ConcurrentWritersCannotBothCommitSameVersion()
    {
        var store = new ConversationStore(path);
        await store.InitializeAsync();
        await store.CreateAsync("alice", "one", [new("e1", "user", "first")]);
        var initial = (await store.ReadAsync("alice", "one"))!;
        var results = await Task.WhenAll(
            Task.Run(() => store.TryUpdateAsync(initial with { Summary = new("first", ["e1"]) }, initial.Version)),
            Task.Run(() => store.TryUpdateAsync(initial with { Summary = new("other", ["e1"]) }, initial.Version)));
        Assert.Single(results, result => result);
    }

    [Fact]
    public async Task InvalidSummaryLeavesPreviousSummaryIntact()
    {
        var store = new ConversationStore(path);
        await store.InitializeAsync();
        await store.CreateAsync("alice", "one", [new("e1", "user", "first")]);
        var original = (await store.ReadAsync("alice", "one"))!;
        Assert.True(await store.TryUpdateAsync(original with { Summary = new("first", ["e1"]) }, original.Version));
        var saved = (await store.ReadAsync("alice", "one"))!;
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.TryUpdateAsync(saved with { Summary = new(new string('x', 4001), ["e1"]) }, saved.Version));
        Assert.Equal("first", (await store.ReadAsync("alice", "one"))!.Summary!.Text);
    }

    [Fact]
    public async Task CorrectingSummarizedEventInvalidatesSummary()
    {
        var store = new ConversationStore(path);
        await store.InitializeAsync();
        await store.CreateAsync("alice", "one", [new("e1", "user", "email alerts")]);
        var original = (await store.ReadAsync("alice", "one"))!;
        Assert.True(await store.TryUpdateAsync(original with { Summary = new("email alerts", ["e1"]) }, original.Version));
        var summarized = (await store.ReadAsync("alice", "one"))!;
        var correction = summarized with { Events = [new("e1", "user", "operations alerts")] };
        Assert.True(await store.TryUpdateAsync(correction, summarized.Version));
        Assert.Null((await store.ReadAsync("alice", "one"))!.Summary);
    }

    [Fact]
    public async Task FailedMemoryDeletionCanBeRetriedAfterReopeningDatabase()
    {
        var store = new ConversationStore(path);
        await store.InitializeAsync();
        await store.CreateAsync("alice", "one", [new("e1", "user", "private fact")]);
        var initial = (await store.ReadAsync("alice", "one"))!;
        Assert.True(await store.TryUpdateAsync(initial with { Summary = new("private fact", ["e1"]) }, initial.Version));
        var request = new PendingForget("alice", "one", "e1", "memories", Guid.NewGuid());
        var failing = new ForgetCoordinator(store, (_, _) => throw new IOException("Qdrant unavailable"));
        await Assert.ThrowsAsync<IOException>(() => failing.ForgetAsync(request));
        var afterFailure = (await store.ReadAsync("alice", "one"))!;
        Assert.Empty(afterFailure.Events);
        Assert.Null(afterFailure.Summary);
        Assert.Single(await store.ListPendingForgetsAsync("alice"));
        Assert.Empty(await store.ListPendingForgetsAsync("bob"));

        var reopened = new ConversationStore(path);
        int calls = 0;
        var recovered = new ForgetCoordinator(reopened, (pending, _) =>
        {
            Assert.Equal(request, pending);
            calls++;
            return Task.CompletedTask;
        });
        await recovered.RetryPendingAsync("alice");
        await recovered.RetryPendingAsync("alice");
        Assert.Equal(1, calls);
        Assert.Empty(await reopened.ListPendingForgetsAsync("alice"));
        Assert.False(await recovered.ForgetAsync(request));
    }

    [Fact]
    public async Task CancelledMemoryDeletionLeavesRecoverableWork()
    {
        var store = new ConversationStore(path);
        await store.InitializeAsync();
        await store.CreateAsync("alice", "one", [new("e1", "user", "private fact")]);
        var request = new PendingForget("alice", "one", "e1", "memories", Guid.NewGuid());
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var coordinator = new ForgetCoordinator(store, (_, _) => Task.FromCanceled(cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => coordinator.ForgetAsync(request));
        Assert.Single(await store.ListPendingForgetsAsync("alice"));
        Assert.Empty((await store.ReadAsync("alice", "one"))!.Events);
    }

    [Fact]
    public async Task ForgetRacingWithStaleWriterDoesNotRestoreDeletedEvent()
    {
        var store = new ConversationStore(path);
        await store.InitializeAsync();
        await store.CreateAsync("alice", "one", [new("e1", "user", "private fact")]);
        var initial = (await store.ReadAsync("alice", "one"))!;
        var request = new PendingForget("alice", "one", "e1", "memories", Guid.NewGuid());
        var coordinator = new ForgetCoordinator(store, (_, _) => Task.CompletedTask);
        Task<bool> forget = Task.Run(() => coordinator.ForgetAsync(request));
        Task<bool> writer = Task.Run(() => store.TryUpdateAsync(
            initial with { Events = [.. initial.Events, new("e2", "user", "other")] }, initial.Version));
        try { await Task.WhenAll(forget, writer); }
        catch (InvalidOperationException) { await forget; }
        var after = (await store.ReadAsync("alice", "one"))!;
        Assert.DoesNotContain(after.Events, item => item.Id == "e1");
        Assert.Null(after.Summary);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.TryUpdateAsync(after with { Events = [.. after.Events, new("e1", "user", "private fact")] }, after.Version));
    }

    public void Dispose()
    {
        if (File.Exists(path)) File.Delete(path);
    }
}
