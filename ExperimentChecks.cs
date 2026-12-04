// Small deterministic checks complement the model replay. The input limit here is
// the demo estimate, not an observation of a model's context-window failure.
public static class ExperimentChecks
{
    public static async Task<object> RunAsync(string host)
    {
        string collection = "agent_memory_checks_" + Guid.NewGuid().ToString("N");
        using var store = new MemoryStore(host, 6334, collection);
        await store.InitializeAsync();
        try
        {
            float[] vector = new float[768];
            vector[0] = 1;
            Guid id = Guid.NewGuid();
            const string oldPreference = "Send alerts to the email inbox.";
            const string newPreference = "Send alerts to the operations channel.";
            await store.SaveAsync(new MemoryRecord { Id = id, Owner = "alice", Text = oldPreference, Source = "event-0", Vector = vector });
            const string question = "Where should alerts be sent?";
            var preferenceCase = new ReplayCase("preference-checkpoint", question, oldPreference, "alice", "", [], [], vector);
            ReplayResult beforeRequest = await Replay.RunAsync(preferenceCase, "retrieval", store);
            string before = (await store.GetAsync("alice", id))?.Text ?? throw new InvalidOperationException("Missing initial preference.");
            await store.SaveAsync(new MemoryRecord { Id = id, Owner = "alice", Text = newPreference, Source = "event-1", Vector = vector }, expectedRevision: 0);
            string after = (await store.GetAsync("alice", id))?.Text ?? throw new InvalidOperationException("Missing corrected preference.");
            ReplayResult afterRequest = await Replay.RunAsync(preferenceCase with { Expected = newPreference }, "retrieval", store);
            var afterSearch = await store.SearchAsync("alice", vector);

            var longCase = new ReplayCase("long-history", "What is the constraint?", "Do not restart", "alice", "", ["Recent turn."],
                ["Do not restart the production database.", new string('x', 2000), "Recent turn."], vector);
            ReplayResult full = await Replay.RunAsync(longCase, "full", null);
            ReplayResult window = await Replay.RunAsync(longCase, "window", null);

            var budgetCase = new ReplayCase("budget", "question", newPreference, "alice", new string('s', 580), [], [], vector);
            ReplayResult budget = await Replay.RunAsync(budgetCase, "retrieval", store);

            // Fixed vectors make the ordering predictable; this verifies selection wiring.
            for (int index = 1; index <= 4; index++)
            {
                float[] distractorVector = new float[768];
                distractorVector[0] = 1;
                distractorVector[1] = index;
                await store.SaveAsync(new MemoryRecord { Id = Guid.NewGuid(), Owner = "alice", Text = $"Distractor {index}", Source = $"distractor-{index}", Vector = distractorVector });
            }
            var ranked = await store.SearchAsync("alice", vector);
            return new
            {
                Preference = new { BeforeExactLookup = before, AfterExactLookup = after,
                    Question = question, BeforeContext = beforeRequest.Context, AfterContext = afterRequest.Context,
                    BeforeScriptedAnswer = Replay.FixtureAnswer(question, beforeRequest.Context),
                    AfterScriptedAnswer = Replay.FixtureAnswer(question, afterRequest.Context),
                    BeforeCorrect = before == oldPreference, AfterCorrect = after == newPreference,
                    CorrectedFactRetrieved = afterSearch.Any(record => record.Id == id && record.Text == newPreference),
                    StaleFactReturnedAfterCorrection = afterSearch.Any(record => record.Text == oldPreference) },
                Ranking = new { EligibleRecords = 5, Requested = 3, Returned = ranked.Select(record => new { record.Id, record.Text }).ToArray(),
                    ExpectedOrder = new[] { newPreference, "Distractor 1", "Distractor 2" },
                    ExpectedOrderMatched = ranked.Select(record => record.Text).SequenceEqual(new[] { newPreference, "Distractor 1", "Distractor 2" }),
                    CorrectedRecordSelected = ranked.Any(record => record.Id == id),
                    AtLeastOneEligibleRecordExcluded = ranked.Count < 5 },
                LongHistory = new { FullEstimatedInputTokens = full.EstimatedInputTokens,
                    FullExceedsDemonstrationLimit = full.EstimatedInputTokens > Replay.MaxEstimatedInputTokens,
                    WindowEstimatedInputTokens = window.EstimatedInputTokens,
                    WindowWithinDemonstrationLimit = window.EstimatedInputTokens <= Replay.MaxEstimatedInputTokens },
                Budget = new { budget.RetrievedIds, budget.IncludedIds,
                    ExcludedIds = budget.RetrievedIds.Except(budget.IncludedIds).ToArray() }
            };
        }
        finally
        {
            await store.DeleteCollectionAsync();
        }
    }
    public static async Task<object> RunLivePreferenceAsync(string host, OllamaClient ollama)
    {
        const string owner = "alice";
        const string question = "Where should alerts be sent?";
        const string original = "Send alerts to the email inbox.";
        const string corrected = "Send alerts to the operations channel.";
        string[] distractors =
        [
            "Send the monthly incident report to the compliance mailbox.",
            "The operations channel announces maintenance windows.",
            "Service alerts are retained for thirty days.",
            "The support desk opens at eight."
        ];
        using var store = new MemoryStore(host, 6334, "agent_memory_live_preference_" + Guid.NewGuid().ToString("N"));
        await store.InitializeAsync();
        try
        {
            Guid relevantId = Guid.NewGuid();
            var candidates = new List<MemoryRecord>();
            foreach (string distractor in distractors)
            {
                var record = await CreateRecord(Guid.NewGuid(), distractor);
                await store.SaveAsync(record);
                candidates.Add(record);
            }

            float[] query = await ollama.EmbedAsync(question);
            await store.SaveAsync(await CreateRecord(relevantId, original));
            object before = await Observe(original);
            await store.SaveAsync(await CreateRecord(relevantId, corrected), expectedRevision: 0);
            object after = await Observe(corrected);
            return new { Question = question, Requested = 3, Before = before, After = after };

            async Task<MemoryRecord> CreateRecord(Guid id, string value) =>
                new() { Id = id, Owner = owner, Text = value, Source = "synthetic-preference", Vector = await ollama.EmbedAsync(value) };

            async Task<object> Observe(string expected)
            {
                var item = new ReplayCase("live-preference", question, expected, owner, "", [], [], query);
                ReplayResult result = await Replay.RunAsync(item, "retrieval", store);
                var answer = await ollama.ChatAsync(question, result.Context);
                var labels = candidates.Select(record => new { record.Id, record.Text, Relevant = false })
                    .Append(new { Id = relevantId, Text = expected, Relevant = true }).ToArray();
                return new { Expected = expected, Candidates = labels, result.RetrievedIds, result.IncludedIds,
                    result.Context, answer.Answer, answer.InputTokens, answer.OutputTokens };
            }
        }
        finally
        {
            await store.DeleteCollectionAsync();
        }
    }
}
