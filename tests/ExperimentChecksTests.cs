using System.Text.Json;

public class ExperimentChecksTests
{
    [Fact]
    public void ScriptedAnswerRequiresTheQuestionAndSupportingContext()
    {
        Assert.Equal("I do not know.", Replay.FixtureAnswer("Where should alerts be sent?", []));
        Assert.Equal("I do not know.", Replay.FixtureAnswer("What is the decision?", ["Send alerts to the email inbox."]));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ReportsCorrectedLookupOverflowEstimateAndExcludedRetrieval()
    {
        string host = Environment.GetEnvironmentVariable("QDRANT_TEST_HOST")
            ?? throw new InvalidOperationException("Set QDRANT_TEST_HOST to run the Qdrant integration test.");
        JsonElement result = JsonSerializer.SerializeToElement(await ExperimentChecks.RunAsync(host));
        JsonElement preference = result.GetProperty("Preference");
        Assert.True(preference.GetProperty("BeforeCorrect").GetBoolean());
        Assert.True(preference.GetProperty("AfterCorrect").GetBoolean());
        Assert.True(preference.GetProperty("CorrectedFactRetrieved").GetBoolean());
        Assert.False(preference.GetProperty("StaleFactReturnedAfterCorrection").GetBoolean());
        Assert.Equal("Send alerts to the email inbox.", preference.GetProperty("BeforeScriptedAnswer").GetString());
        Assert.Equal("Send alerts to the operations channel.", preference.GetProperty("AfterScriptedAnswer").GetString());
        JsonElement ranking = result.GetProperty("Ranking");
        Assert.True(ranking.GetProperty("CorrectedRecordSelected").GetBoolean());
        Assert.True(ranking.GetProperty("AtLeastOneEligibleRecordExcluded").GetBoolean());
        Assert.True(ranking.GetProperty("ExpectedOrderMatched").GetBoolean());
        Assert.Equal(new[] { "Send alerts to the operations channel.", "Distractor 1", "Distractor 2" },
            ranking.GetProperty("Returned").EnumerateArray().Select(item => item.GetProperty("Text").GetString()).ToArray());
        Assert.Contains("Send alerts to the email inbox.", preference.GetProperty("BeforeContext").EnumerateArray().Select(item => item.GetString()));
        Assert.Contains("Send alerts to the operations channel.", preference.GetProperty("AfterContext").EnumerateArray().Select(item => item.GetString()));
        JsonElement longHistory = result.GetProperty("LongHistory");
        Assert.True(longHistory.GetProperty("FullExceedsDemonstrationLimit").GetBoolean());
        Assert.True(longHistory.GetProperty("WindowWithinDemonstrationLimit").GetBoolean());
        Assert.NotEmpty(result.GetProperty("Budget").GetProperty("ExcludedIds").EnumerateArray());
    }
}
