using System.Text.Json;

public class ExperimentChecksTests
{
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
        JsonElement longHistory = result.GetProperty("LongHistory");
        Assert.True(longHistory.GetProperty("FullExceedsDemonstrationLimit").GetBoolean());
        Assert.True(longHistory.GetProperty("WindowWithinDemonstrationLimit").GetBoolean());
        Assert.NotEmpty(result.GetProperty("Budget").GetProperty("ExcludedIds").EnumerateArray());
    }
}
