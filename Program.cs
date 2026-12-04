using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.AI;

if (args.Length == 2 && args[0] is "forget-write" or "forget-fail" or "forget-read" or "forget-recover")
{
    if (!args[1].StartsWith("forget_test_", StringComparison.Ordinal))
        throw new ArgumentException("Forget probe collections must begin with forget_test_.");
    string db = Environment.GetEnvironmentVariable("SESSION_DB")
        ?? throw new InvalidOperationException("Set SESSION_DB to a dedicated probe database.");
    string qdrantHost = Environment.GetEnvironmentVariable("QDRANT_HOST") ?? "localhost";
    var sessionStore = new ConversationStore(db);
    await sessionStore.InitializeAsync();
    using var memoryStore = new MemoryStore(qdrantHost, 6334, args[1], sessionStore);
    float[] vector = new float[768];
    vector[0] = 1;
    var memoryId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    var canaryId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    var request = new PendingForget("forget-test", args[1], "event-1", args[1], memoryId);
    if (args[0] is "forget-write" or "forget-fail")
    {
        await memoryStore.InitializeAsync();
        if (!await sessionStore.CreateAsync("forget-test", args[1], [new("event-1", "user", "private fact"), new("event-2", "user", "ordinary fact")]))
            throw new InvalidOperationException("Probe session already exists.");
        var snapshot = await sessionStore.ReadAsync("forget-test", args[1]) ?? throw new InvalidOperationException("Missing probe.");
        if (!await sessionStore.TryUpdateAsync(snapshot with { Summary = new("private fact; ordinary fact", ["event-1", "event-2"]) }, snapshot.Version))
            throw new InvalidOperationException("Could not store probe summary.");
        await memoryStore.SaveAsync(new MemoryRecord { Id = memoryId, Owner = "forget-test", Text = "private fact", Source = args[1] + ":event-1", Vector = vector });
        await memoryStore.SaveAsync(new MemoryRecord { Id = canaryId, Owner = "forget-test", Text = "surviving canary", Source = args[1] + ":event-2", Vector = vector });
        var coordinator = new ForgetCoordinator(sessionStore, (pending, token) =>
            args[0] == "forget-fail"
                ? Task.FromException(new IOException("Simulated Qdrant outage"))
                : memoryStore.DeleteAsync(pending.Owner, pending.MemoryId, token));
        if (args[0] == "forget-fail")
        {
            try { await coordinator.ForgetAsync(request); throw new InvalidOperationException("Expected a simulated failure."); }
            catch (IOException) { Console.WriteLine("Deletion is pending after the simulated outage."); }
            if (await sessionStore.GetPendingForgetAsync(request.Owner, request.SessionId, request.EventId) != request)
                throw new InvalidOperationException("Expected a pending deletion.");
            try { await memoryStore.SearchAsync("forget-test", vector); }
            catch (InvalidOperationException) { return 0; }
            throw new InvalidOperationException("Pending deletion did not block memory search.");
        }
        else
        {
            if (!await coordinator.ForgetAsync(request)) throw new InvalidOperationException("Forget did not run.");
            Console.WriteLine("Forgot source event, derived summary, and Qdrant point.");
        }
    }
    else
    {
        var snapshot = await sessionStore.ReadAsync("forget-test", args[1]) ?? throw new InvalidOperationException("Missing probe.");
        if (args[0] == "forget-recover")
        {
            var pending = await sessionStore.GetPendingForgetAsync("forget-test", args[1], "event-1");
            if (pending is null || pending.Collection != args[1] || pending.MemoryId != memoryId)
                throw new InvalidOperationException("No matching pending deletion for this probe.");
            var coordinator = new ForgetCoordinator(sessionStore, async (item, token) =>
            {
                using var targetStore = new MemoryStore(qdrantHost, 6334, item.Collection, sessionStore);
                await targetStore.DeleteAsync(item.Owner, item.MemoryId, token);
            });
            await coordinator.ForgetAsync(pending);
        }
        using var independentStore = new MemoryStore(qdrantHost, 6334, args[1]);
        var deletedPoint = await independentStore.GetAsync("forget-test", memoryId);
        var canary = await independentStore.GetAsync("forget-test", canaryId);
        if (snapshot.Events.Length != 1 || snapshot.Events[0].Id != "event-2" || snapshot.Summary is not null || deletedPoint is not null || canary?.Text != "surviving canary" ||
            await sessionStore.GetPendingForgetAsync("forget-test", args[1], "event-1") is not null)
            throw new InvalidOperationException("Forgotten content or pending deletion was found.");
        if (!await sessionStore.TryUpdateAsync(snapshot with { Summary = new(snapshot.Events[0].Text, ["event-2"]) }, snapshot.Version))
            throw new InvalidOperationException("Could not rebuild summary.");
        var reopened = new ConversationStore(db);
        var rebuilt = await reopened.ReadAsync("forget-test", args[1]) ?? throw new InvalidOperationException("Missing rebuilt probe.");
        if (rebuilt.Summary?.Text != "ordinary fact" || rebuilt.Events.Any(item => item.Id == "event-1"))
            throw new InvalidOperationException("Rebuilt state contained forgotten content.");
        await memoryStore.DeleteCollectionAsync();
        Console.WriteLine("Forgotten content remained absent after restart.");
    }
    return 0;
}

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
var liveModels = ollama is null ? null : await ollama.GetModelIdentitiesAsync();
string databasePath = Environment.GetEnvironmentVariable("SESSION_DB")
    ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[1]))!, "sessions.db");
var conversations = new ConversationStore(databasePath);
await conversations.InitializeAsync();
var recovery = new ForgetCoordinator(conversations, async (pending, cancellationToken) =>
{
    using var pendingStore = new MemoryStore(host, 6334, pending.Collection, conversations);
    await pendingStore.InitializeAsync(cancellationToken);
    await pendingStore.DeleteAsync(pending.Owner, pending.MemoryId, cancellationToken);
});
await recovery.RetryPendingAsync("alice");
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
var forgetChecks = new List<object>();
foreach (Case item in cases)
{
    string[] history = item.NewSession ? item.Recent : item.Older.Concat(item.Recent).ToArray();
    ConversationEvent[] events = history.Select((text, index) =>
        new ConversationEvent($"event-{index}", item.Roles[index].ToString(), text)).ToArray();
    string sessionId = item.Id + "-" + Guid.NewGuid().ToString("N");
    await conversations.CreateAsync("alice", sessionId, events);
    string? priorSessionId = null;
    if (item.NewSession)
    {
        priorSessionId = item.Id + "-prior-" + Guid.NewGuid().ToString("N");
        var priorEvents = item.Older.Select((text, index) =>
            new ConversationEvent($"event-{index}", index == 0 ? "user" : "assistant", text)).ToArray();
        await conversations.CreateAsync("alice", priorSessionId, priorEvents);
    }
    ConversationSnapshot snapshot = await conversations.ReadAsync("alice", sessionId)
        ?? throw new InvalidOperationException("Conversation was not created.");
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
    int embeddingCallsBefore = ollama?.EmbeddingCalls ?? 0;
    long? embeddingTokensBefore = ollama?.EmbeddingInputTokens;
    float[] fixedVector = new float[768];
    fixedVector[0] = 1;
    float[] memoryVector = ollama is null || item.MemoryText.Length == 0 ? fixedVector : await ollama.EmbedAsync(item.MemoryText);
    float[] queryVector = ollama is null ? fixedVector : await ollama.EmbedAsync(item.Question);
    embeddingTimer.Stop();
    if (memoryVector.Length != 768 || queryVector.Length != 768) throw new InvalidOperationException("Expected 768-dimensional nomic embeddings.");
    if (!item.NewSession && !string.IsNullOrWhiteSpace(summary))
    {
        var summaryValue = new ConversationSummary(summary, events.Take(item.Older.Length).Select(item => item.Id).ToArray());
        if (!await conversations.TryUpdateAsync(snapshot with { Summary = summaryValue }, snapshot.Version))
            throw new InvalidOperationException("Conversation changed while storing its summary.");
        snapshot = await conversations.ReadAsync("alice", sessionId)
            ?? throw new InvalidOperationException("Conversation disappeared.");
    }
    var scenario = new ReplayCase(item.Id, item.Question, item.Expected, "alice", snapshot.Summary?.Text ?? "", item.Recent, snapshot.Events.Select(item => item.Text).ToArray(), queryVector, item.Roles);
    string collection = "agent_memory_" + Guid.NewGuid().ToString("N");
    using var store = new MemoryStore(host, 6334, collection, conversations);
    await store.InitializeAsync();
    if (item.Id == "updated-preference")
    {
        string previous = "Send alerts to the email inbox.";
        embeddingTimer.Start();
        float[] previousVector = ollama is null ? fixedVector : await ollama.EmbedAsync(previous);
        embeddingTimer.Stop();
        await store.SaveAsync(new MemoryRecord { Id = Guid.Parse("cb0d3404-044e-4729-9b16-60e06037c459"), Owner = "alice", Text = previous, Source = sessionId + ":event-0", Vector = previousVector });
    }
    if (item.MemoryText.Length > 0)
        await store.SaveAsync(new MemoryRecord { Id = Guid.Parse("cb0d3404-044e-4729-9b16-60e06037c459"), Owner = "alice", Text = item.MemoryText, Source = item.NewSession ? priorSessionId + ":event-0" : sessionId + (item.Id == "updated-preference" ? ":event-1" : ":event-0"), Vector = memoryVector },
            expectedRevision: item.Id == "updated-preference" ? 0 : null);
    float[] distractor = new float[768];
    distractor[1] = 1;
    string distractorText = "The office printer needs more paper.";
    embeddingTimer.Start();
    if (ollama is not null) distractor = await ollama.EmbedAsync(distractorText);
    embeddingTimer.Stop();
    int embeddingCalls = (ollama?.EmbeddingCalls ?? 0) - embeddingCallsBefore;
    long? embeddingInputTokens = ollama?.EmbeddingInputTokens - embeddingTokensBefore;
    await store.SaveAsync(new MemoryRecord { Id = Guid.Parse("cb0d3404-044e-4729-9b16-60e06037c460"), Owner = "alice", Text = distractorText, Source = "unrelated-event", Vector = distractor });
    await store.SaveAsync(new MemoryRecord { Id = Guid.Parse("cb0d3404-044e-4729-9b16-60e06037c461"), Owner = "bob", Text = "Bob has a different preference.", Source = "other-user", Vector = memoryVector });
    MemoryRecord? exactPreference = item.Id == "updated-preference"
        ? await store.GetAsync("alice", Guid.Parse("cb0d3404-044e-4729-9b16-60e06037c459"))
        : null;
    foreach (string policy in new[] { "full", "window", "summary", "retrieval" })
    {
        var timer = Stopwatch.StartNew();
        ReplayResult result = await Replay.RunAsync(scenario, policy, store);
        var answer = ollama is null ? (Answer: Replay.FixtureAnswer(scenario.Question, result.Context), InputTokens: (long?)null, OutputTokens: (long?)null) : await ollama.ChatAsync(scenario.Question, result.Context);
        timer.Stop();
        string? relevantId = item.MemoryText.Length == 0 ? null : "cb0d3404-044e-4729-9b16-60e06037c459";
        RetrievalMetrics? metrics = policy == "retrieval" ? Replay.ScoreRetrieval(result.RetrievedIds, relevantId) : null;
        results.Add(new
        {
            result.Case,
            result.Policy,
            result.Context,
            result.RetrievedIds,
            result.IncludedIds,
            result.ContextCharacters,
            result.EstimatedInputTokens,
            result.Expected,
            result.FactPresent,
            ExactPreference = exactPreference?.Text,
            RelevantId = relevantId,
            PrecisionAt3 = metrics?.Precision,
            RecallAt3 = metrics?.Recall,
            FalsePositives = metrics?.FalsePositives,
            answer.Answer,
            answer.InputTokens,
            answer.OutputTokens,
            Summary = summary,
            SummaryInputTokens = summaryInput,
            SummaryOutputTokens = summaryOutput,
            SummaryMilliseconds = summaryTimer.ElapsedMilliseconds,
            EmbeddingCalls = embeddingCalls,
            EmbeddingInputTokens = embeddingInputTokens,
            EmbeddingMilliseconds = embeddingTimer.ElapsedMilliseconds,
            ElapsedMilliseconds = timer.ElapsedMilliseconds
        });
        Console.WriteLine($"{item.Id}/{policy}: exact fact in context = {result.FactPresent}; answer: {answer.Answer}");
    }
    if (item.Id == "constraint")
    {
        var request = new PendingForget("alice", sessionId, "event-0", collection, Guid.Parse("cb0d3404-044e-4729-9b16-60e06037c459"));
        var coordinator = new ForgetCoordinator(conversations, async (pending, cancellationToken) =>
        {
            if (pending.Collection != collection) throw new InvalidOperationException("Unexpected memory collection.");
            await store.DeleteAsync(pending.Owner, pending.MemoryId, cancellationToken);
        });
        bool deleted = await coordinator.ForgetAsync(request);
        var after = await conversations.ReadAsync("alice", sessionId) ?? throw new InvalidOperationException("Conversation disappeared.");
        var remaining = await store.SearchAsync("alice", queryVector);
        using var independentStore = new MemoryStore(host, 6334, collection);
        bool memoryGone = await independentStore.GetAsync("alice", request.MemoryId) is null;
        bool guardedMemoryGone = remaining.All(memory => memory.Id != request.MemoryId);
        var postForgetScenario = scenario with { Full = after.Events.Select(eventItem => eventItem.Text).ToArray(), Summary = "", Roles = null };
        ReplayResult postForgetRequest = await Replay.RunAsync(postForgetScenario, "full", store);
        bool paraphraseRemains = postForgetRequest.Context.Any(text => text.Contains("avoid restarting the production database", StringComparison.OrdinalIgnoreCase));
        if (!deleted || !memoryGone || !guardedMemoryGone || !paraphraseRemains || after.Summary is not null || after.Events.Any(eventItem => eventItem.Id == request.EventId))
            throw new InvalidOperationException("Forget verification failed.");
        forgetChecks.Add(new { request.SessionId, EventRemoved = true, SummaryInvalidated = true, MemoryRemoved = true, ParaphraseRemains = paraphraseRemains, PostForgetContext = postForgetRequest.Context });
    }
    await store.DeleteCollectionAsync();
}
object experimentChecks = await ExperimentChecks.RunAsync(host);
var livePreference = ollama is null ? null : await ExperimentChecks.RunLivePreferenceAsync(host, ollama);
var finalModels = ollama is null ? null : await ollama.GetModelIdentitiesAsync();
if (liveModels is not null && !liveModels.SequenceEqual(finalModels!))
    throw new InvalidOperationException("Ollama model digests changed during replay.");
string? sourceRevision = Environment.GetEnvironmentVariable("REPLAY_SOURCE_REVISION");
if (string.IsNullOrWhiteSpace(sourceRevision)) sourceRevision = null;
await File.WriteAllTextAsync(args[1], JsonSerializer.Serialize(new { Live = live, SourceRevision = sourceRevision, Models = liveModels, Results = results, ForgetChecks = forgetChecks, ExperimentChecks = experimentChecks, LivePreference = livePreference }, new JsonSerializerOptions { WriteIndented = true }));
return 0;

internal record Case(string Id, string Question, string Expected, string[] Older, string[] Recent, string Summary, string MemoryText, bool NewSession, ChatRole[] Roles);
