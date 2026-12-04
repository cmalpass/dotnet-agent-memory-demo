using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OllamaSharp;

public sealed class OllamaClient(Uri endpoint) : IDisposable
{
    private readonly HttpClient client = new() { BaseAddress = endpoint, Timeout = TimeSpan.FromMinutes(10) };
    private readonly IChatClient chatClient = new OllamaApiClient(endpoint, "qwen2.5:3b");
    private long embeddingTokens;
    private bool embeddingUsageAvailable = true;
    public int EmbeddingCalls { get; private set; }
    public long? EmbeddingInputTokens => embeddingUsageAvailable ? embeddingTokens : null;

    public async Task<float[]> EmbedAsync(string text)
    {
        using var response = await client.PostAsJsonAsync("api/embed", new { model = "nomic-embed-text", input = text, truncate = false });
        response.EnsureSuccessStatusCode();
        using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        EmbeddingCalls++;
        if (json.RootElement.TryGetProperty("prompt_eval_count", out JsonElement count))
            embeddingTokens += count.GetInt64();
        else
            embeddingUsageAvailable = false;
        return json.RootElement.GetProperty("embeddings")[0].EnumerateArray().Select(x => x.GetSingle()).ToArray();
    }

    public async Task<(string Answer, long? InputTokens, long? OutputTokens)> ChatAsync(string question, IEnumerable<string> context)
    {
        string prompt = Replay.PromptPrefix +
            string.Join("\n", context) + "\nQuestion: " + question;
        ChatResponse response = await chatClient.GetResponseAsync(
            [new ChatMessage(ChatRole.User, prompt)], new ChatOptions { Temperature = 0, MaxOutputTokens = Replay.ReservedOutputTokens });
        return (response.Text, response.Usage?.InputTokenCount, response.Usage?.OutputTokenCount);
    }

    public void Dispose()
    {
        chatClient.Dispose();
        client.Dispose();
    }
}
