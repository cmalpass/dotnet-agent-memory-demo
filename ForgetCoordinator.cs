public sealed class ForgetCoordinator(
    ConversationStore conversations,
    Func<PendingForget, CancellationToken, Task> deleteMemory)
{
    public async Task<bool> ForgetAsync(PendingForget request, CancellationToken cancellationToken = default)
    {
        if (!await conversations.QueueForgetAsync(request, cancellationToken)) return false;
        await ApplyAsync(request, cancellationToken);
        return true;
    }

    public async Task RetryPendingAsync(string owner, CancellationToken cancellationToken = default)
    {
        foreach (PendingForget request in await conversations.ListPendingForgetsAsync(owner, cancellationToken))
            await ApplyAsync(request, cancellationToken);
    }

    private async Task ApplyAsync(PendingForget request, CancellationToken cancellationToken)
    {
        await deleteMemory(request, cancellationToken);
        await conversations.CompleteForgetAsync(request, cancellationToken);
    }
}
