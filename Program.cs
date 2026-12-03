using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;

if (args.Length == 2 && args[0] is "restart-write" or "restart-read")
{
    if (!args[1].StartsWith("restart_test_", StringComparison.Ordinal))
        throw new ArgumentException("Restart probe collections must begin with restart_test_.");
    string qdrantHost = Environment.GetEnvironmentVariable("QDRANT_HOST") ?? "localhost";
    using var restartStore = new MemoryStore(qdrantHost, 6334, args[1]);
    await restartStore.InitializeAsync();
    float[] probeVector = new float[768];
    probeVector[0] = 1;
    var probeId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    if (args[0] == "restart-write")
    {
        await restartStore.SaveAsync(new MemoryRecord { Id = probeId, Owner = "restart-test", Text = "survives restart", Source = "test", Vector = probeVector });
        Console.WriteLine("Stored restart probe.");
    }
    else
    {
        var found = await restartStore.SearchAsync("restart-test", probeVector);
        if (found.Count != 1 || found[0].Id != probeId || found[0].Text != "survives restart")
            throw new InvalidOperationException("Restart probe did not survive.");
        await restartStore.DeleteCollectionAsync();
        Console.WriteLine("Restart probe survived; its collection was removed.");
    }
    return 0;
}

if (args.Length is < 2 or > 3 || args[0] != "replay")
{
    Console.Error.WriteLine("Usage: dotnet run -- replay <output.json> [--live]");
    return 2;
}
bool live = args.Length == 3 && args[2] == "--live";
if (args.Length == 3 && !live) throw new ArgumentException("Unknown option");
string host = Environment.GetEnvironmentVariable("QDRANT_HOST") ?? "localhost";
string ollamaUrl = Environment.GetEnvironmentVariable("OLLAMA_URL") ?? "http://localhost:11434/";
using var ollama = live ? new OllamaClient(new Uri(ollamaUrl)) : null;
Case[] cases = [
    new("constraint", "What constraint should you observe?", "Do not restart the production database",
        ["Do not restart the production database.", "I will avoid restarting the production database."],
        ["The service is timing out.", "I will check its dependencies."], "The production database must not be restarted.", "Do not restart the production database", false, [ChatRole.User, ChatRole.Assistant, ChatRole.User, ChatRole.Assistant]),
    new("updated-preference", "Where should alerts be sent?", "Send alerts to the operations channel",
        ["Send alerts to the email inbox.", "Change that: Send alerts to the operations channel.", "I will use the operations channel."],
        ["The service is timing out.", "I will check its dependencies."], "Send alerts to the operations channel.", "Send alerts to the operations channel", false, [ChatRole.User, ChatRole.User, ChatRole.Assistant, ChatRole.User, ChatRole.Assistant]),
    new("cross-session", "What did we decide about deployment?", "Wait until the maintenance window",
        ["We decided to delay deployment. Wait until the maintenance window.", "I recorded the decision."],
        [], "", "For deployment, wait until the maintenance window.", true, []),
    new("unknown", "Who approved the rollout?", "I do not know",
        ["The deployment has not yet been approved.", "I will ask the team."],
        ["The rollout is pending.", "I will check for updates."], "The rollout is pending.",
        "", false, [ChatRole.User, ChatRole.Assistant, ChatRole.User, ChatRole.Assistant])
];
var results = new List<object>();
foreach (Case item in cases)
{
    string summary = item.Summary;
    long? summaryInput = null, summaryOutput = null;
    var summaryTimer = Stopwatch.StartNew();
    if (ollama is not null && !item.NewSession)
    {
        var summarized = await ollama.ChatAsync("Summarize the conversation accurately, preserving decisions and constraints.", item.Older);
        summary = summarized.Answer;
        summaryInput = summarized.InputTokens;
        summaryOutput = summarized.OutputTokens;
    }
    summaryTimer.Stop();
    var embeddingTimer = Stopwatch.StartNew();
    float[] fixedVector = new float[768];
    fixedVector[0] = 1;
    float[] memoryVector = ollama is null || item.MemoryText.Length == 0 ? fixedVector : await ollama.EmbedAsync(item.MemoryText);
    float[] queryVector = ollama is null ? fixedVector : await ollama.EmbedAsync(item.Question);
    embeddingTimer.Stop();
    if (memoryVector.Length != 768 || queryVector.Length != 768) throw new InvalidOperationException("Expected 768-dimensional nomic embeddings.");
    var scenario = new ReplayCase(item.Id, item.Question, item.Expected, "alice", summary, item.Recent, (item.NewSession ? item.Recent : item.Older.Concat(item.Recent).ToArray()), queryVector, item.Roles);
    string collection = "agent_memory_" + Guid.NewGuid().ToString("N");
    using var store = new MemoryStore(host, 6334, collection);
    await store.InitializeAsync();
    if (item.MemoryText.Length > 0)
        await store.SaveAsync(new MemoryRecord { Id = Guid.Parse("cb0d3404-044e-4729-9b16-60e06037c459"), Owner = "alice", Text = item.MemoryText, Source = item.Id + "-session-1", Vector = memoryVector });
    float[] distractor = new float[768];
    distractor[1] = 1;
    string distractorText = "The office printer needs more paper.";
    embeddingTimer.Start();
    if (ollama is not null) distractor = await ollama.EmbedAsync(distractorText);
    embeddingTimer.Stop();
    await store.SaveAsync(new MemoryRecord { Id = Guid.Parse("cb0d3404-044e-4729-9b16-60e06037c460"), Owner = "alice", Text = distractorText, Source = "unrelated-event", Vector = distractor });
    await store.SaveAsync(new MemoryRecord { Id = Guid.Parse("cb0d3404-044e-4729-9b16-60e06037c461"), Owner = "bob", Text = "Bob has a different preference.", Source = "other-user", Vector = memoryVector });
    foreach (string policy in new[] { "full", "window", "summary", "retrieval" })
    {
        var timer = Stopwatch.StartNew();
        ReplayResult result = await Replay.RunAsync(scenario, policy, store);
        var answer = ollama is null ? (Answer: FixtureAnswer(scenario.Question, result.Context), InputTokens: (long?)null, OutputTokens: (long?)null) : await ollama.ChatAsync(scenario.Question, result.Context);
        timer.Stop();
        string? relevantId = item.MemoryText.Length == 0 ? null : "cb0d3404-044e-4729-9b16-60e06037c459";
        RetrievalMetrics? metrics = policy == "retrieval" ? Replay.ScoreRetrieval(result.RetrievedIds, relevantId) : null;
        results.Add(new { result.Case, result.Policy, result.Context, result.RetrievedIds, result.IncludedIds, result.ContextCharacters, result.Expected, result.FactPresent, RelevantId = relevantId, PrecisionAt3 = metrics?.Precision, RecallAt3 = metrics?.Recall, FalsePositives = metrics?.FalsePositives, answer.Answer, answer.InputTokens, answer.OutputTokens, Summary = summary, SummaryInputTokens = summaryInput, SummaryOutputTokens = summaryOutput, SummaryMilliseconds = summaryTimer.ElapsedMilliseconds, EmbeddingMilliseconds = embeddingTimer.ElapsedMilliseconds, ElapsedMilliseconds = timer.ElapsedMilliseconds });
        Console.WriteLine($"{item.Id}/{policy}: exact fact in context = {result.FactPresent}; answer: {answer.Answer}");
    }
    await store.DeleteCollectionAsync();
}
await File.WriteAllTextAsync(args[1], JsonSerializer.Serialize(new { Live = live, Results = results }, new JsonSerializerOptions { WriteIndented = true }));
return 0;

static string FixtureAnswer(string question, IEnumerable<string> context)
{
    string combined = string.Join(" ", context);
    if (question.Contains("constraint", StringComparison.OrdinalIgnoreCase) &&
        combined.Contains("not restart", StringComparison.OrdinalIgnoreCase))
        return "Do not restart the production database.";
    if (question.Contains("alerts", StringComparison.OrdinalIgnoreCase) &&
        combined.Contains("operations channel", StringComparison.OrdinalIgnoreCase))
        return "Send alerts to the operations channel.";
    if (question.Contains("deployment", StringComparison.OrdinalIgnoreCase) &&
        combined.Contains("maintenance window", StringComparison.OrdinalIgnoreCase))
        return "Wait until the maintenance window.";
    return "I do not know.";
}

internal record Case(string Id, string Question, string Expected, string[] Older, string[] Recent, string Summary, string MemoryText, bool NewSession, ChatRole[] Roles);
