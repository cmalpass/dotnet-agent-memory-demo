using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;

#pragma warning disable MAAI001

public record ReplayCase(string Id, string Question, string Expected, string Owner, string Summary, string[] Recent, string[] Full, float[] QueryVector, ChatRole[]? Roles = null);
public record ReplayResult(string Case, string Policy, string[] Context, string[] RetrievedIds, string[] IncludedIds, string Expected, bool FactPresent, int ContextCharacters, long ElapsedMilliseconds);
public record RetrievalMetrics(double? Precision, double? Recall, int FalsePositives);

public static class Replay
{
    // The character limit is a deterministic demo budget, not a model token count.
    public const int ContextCharacterBudget = 1200;

    public static RetrievalMetrics ScoreRetrieval(IReadOnlyCollection<string> ids, string? relevantId)
    {
        int relevantRetrieved = relevantId is not null && ids.Contains(relevantId) ? 1 : 0;
        double? precision = ids.Count > 0 ? (double)relevantRetrieved / ids.Count : null;
        double? recall = relevantId is not null ? relevantRetrieved : null;
        return new(precision, recall, ids.Count - relevantRetrieved);
    }

    public static async Task<ReplayResult> RunAsync(ReplayCase item, string policy, MemoryStore? store)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var context = new List<string>();
        var retrievedIds = new List<string>();
        var includedIds = new List<string>();
        string[] recent = item.Recent;
        if (policy is "window" or "summary" or "retrieval" && item.Recent.Length > 0)
        {
            if (item.Roles is not null && item.Roles.Length != item.Full.Length)
                throw new ArgumentException("Each history message needs a role.");
            var messages = item.Full.Select((text, index) =>
                new ChatMessage(item.Roles?[index] ?? ChatRole.User, text)).ToArray();
            var strategy = new TruncationCompactionStrategy(
                CompactionTriggers.MessagesExceed(item.Recent.Length),
                minimumPreservedGroups: item.Recent.Length);
            recent = (await CompactionProvider.CompactAsync(strategy, messages))
                .Select(message => message.Text ?? "").ToArray();
        }
        switch (policy)
        {
            case "full": context.AddRange(item.Full); break;
            case "window": context.AddRange(recent); break;
            case "summary":
            case "retrieval":
                if (!string.IsNullOrWhiteSpace(item.Summary)) context.Add(item.Summary);
                context.AddRange(recent);
                break;
            default: throw new ArgumentException("Unknown replay policy", nameof(policy));
        }
        int characters = context.Sum(text => text.Length);
        if (policy != "full" && characters > ContextCharacterBudget)
            throw new InvalidOperationException("Required summary and recent context exceed the configured budget.");
        if (policy == "retrieval")
        {
            if (store is null) throw new InvalidOperationException("Retrieval needs Qdrant.");
            foreach (MemoryRecord memory in await store.SearchAsync(item.Owner, item.QueryVector))
            {
                string id = memory.Id.ToString();
                retrievedIds.Add(id);
                if (characters + memory.Text.Length > ContextCharacterBudget) continue;
                includedIds.Add(id);
                context.Add(memory.Text);
                characters += memory.Text.Length;
            }
        }
        timer.Stop();
        return new(item.Id, policy, context.ToArray(), retrievedIds.ToArray(), includedIds.ToArray(), item.Expected,
            context.Any(text => text.Contains(item.Expected, StringComparison.OrdinalIgnoreCase)), characters, timer.ElapsedMilliseconds);
    }

}
