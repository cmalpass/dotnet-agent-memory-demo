public class ReplayTests
{
    private static readonly ReplayCase Example = new(
        "one", "What constraint?", "no restart", "alice", "The service times out.",
        ["The service times out."], ["no restart", "The service times out."], [1, 0, 0]);

    [Fact]
    public async Task WindowDoesNotContainEarlierConstraint()
    {
        ReplayResult result = await Replay.RunAsync(Example, "window", null);
        Assert.False(result.FactPresent);
        Assert.Single(result.Context);
    }

    [Fact]
    public async Task FullHistoryContainsEarlierConstraint()
    {
        ReplayResult result = await Replay.RunAsync(Example, "full", null);
        Assert.True(result.FactPresent);
    }

    [Fact]
    public async Task RetrievalRequiresAStore()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => Replay.RunAsync(Example, "retrieval", null));
    }

    [Fact]
    public async Task RejectsOversizedRequiredContext()
    {
        string text = new('x', Replay.ContextCharacterBudget + 1);
        ReplayCase oversized = Example with { Recent = [text], Full = [text] };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Replay.RunAsync(oversized, "window", null));
    }

    [Fact]
    public async Task RejectsUnknownPolicy()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Replay.RunAsync(Example, "unknown", null));
    }
}
