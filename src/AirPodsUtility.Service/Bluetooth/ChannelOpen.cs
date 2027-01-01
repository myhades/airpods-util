namespace AirPodsUtility.Service;

// Never charge Windows authentication / profile ordering to a request
// that hasn't been sent. The existing pipe budget still bounds both phases.
internal sealed class ChannelOpen
{
    private readonly TaskCompletionSource _sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource<int> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool Sent => _sent.Task.IsCompleted;
    internal void MarkSent() => _sent.TrySetResult();

    internal async Task<int> WaitAsync(TimeSpan responseTimeout, CancellationToken gone)
    {
        if (Sent) return await Completion.Task.WaitAsync(responseTimeout, gone).ConfigureAwait(false);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(gone);
        lifetime.CancelAfter(TimeSpan.FromSeconds(15));
        // ACL loss can complete the channel before the request is sent.
        await Task.WhenAny(_sent.Task, Completion.Task).WaitAsync(lifetime.Token).ConfigureAwait(false);
        return await Completion.Task.WaitAsync(responseTimeout, lifetime.Token).ConfigureAwait(false);
    }
}
