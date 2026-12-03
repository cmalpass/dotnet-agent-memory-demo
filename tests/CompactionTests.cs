using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;

#pragma warning disable MAAI001

public class CompactionTests
{
    [Fact]
    public async Task TruncationNeverSeparatesToolCallAndResult()
    {
        ChatMessage[] history =
        [
            new(ChatRole.System, "Follow the user's constraints."),
            new(ChatRole.User, "Earlier question"),
            new(ChatRole.Assistant, [new FunctionCallContent("call-1", "lookup", new Dictionary<string, object?>())]),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", "found")]),
            new(ChatRole.User, "Latest question")
        ];
        var strategy = new TruncationCompactionStrategy(CompactionTriggers.MessagesExceed(2), minimumPreservedGroups: 1);
        ChatMessage[] result = (await CompactionProvider.CompactAsync(strategy, history)).ToArray();
        bool hasCall = result.SelectMany(message => message.Contents).OfType<FunctionCallContent>().Any();
        bool hasResult = result.SelectMany(message => message.Contents).OfType<FunctionResultContent>().Any();
        Assert.Equal(hasCall, hasResult);
        Assert.Contains(result, message => message.Role == ChatRole.System);
        Assert.Contains(result, message => message.Text == "Latest question");
    }

    [Fact]
    public async Task PreservingToolGroupKeepsBothCallAndResult()
    {
        ChatMessage[] history =
        [
            new(ChatRole.User, "Earlier question"),
            new(ChatRole.Assistant, [new FunctionCallContent("call-1", "lookup", new Dictionary<string, object?>())]),
            new(ChatRole.Tool, [new FunctionResultContent("call-1", "found")]),
            new(ChatRole.User, "Latest question")
        ];
        var strategy = new TruncationCompactionStrategy(CompactionTriggers.MessagesExceed(2), minimumPreservedGroups: 2);
        ChatMessage[] result = (await CompactionProvider.CompactAsync(strategy, history)).ToArray();
        Assert.Contains(result.SelectMany(message => message.Contents), content => content is FunctionCallContent);
        Assert.Contains(result.SelectMany(message => message.Contents), content => content is FunctionResultContent);
    }
}
