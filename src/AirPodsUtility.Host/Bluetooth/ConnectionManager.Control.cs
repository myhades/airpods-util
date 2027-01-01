namespace AirPodsUtility.Host.Core;

public sealed partial class ConnectionManager
{
    // Subscribe before checking the live link. A presentation-only retained
    // session cannot complete an explicit request for a control channel.
    internal async Task<bool> EnsureConnectedAsync(ulong address, CancellationToken ct)
    {
        var up = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLink(ulong id, bool live)
        {
            if (id == address && live) up.TrySetResult();
        }
        void OnAttach(AapSession pair)
        {
            if (pair.Address == address) attached.TrySetResult();
        }
        LinkChanged += OnLink;
        Attached += OnAttach;
        try
        {
            if (!IsLinkUp(address)) await up.Task.WaitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (Session?.Address != address &&
                !await Task.Run(() => ConnectAsync(address, ct), ct).WaitAsync(ct).ConfigureAwait(false))
                await attached.Task.WaitAsync(ct).ConfigureAwait(false);
            return IsLinkUp(address) && Session?.Address == address;
        }
        finally
        {
            LinkChanged -= OnLink;
            Attached -= OnAttach;
        }
    }

    internal async Task<bool> VerifyControlAsync(AapSession original, CancellationToken ct) =>
        original is { State.Status: SessionStatus.Ready, State.InitialReportDone: true } &&
        original == Session && Models.FromModelNumber(original.State.ModelNumber) != null &&
        await original.ProbeAsync().WaitAsync(ct).ConfigureAwait(false) &&
        original == Session && IsLinkUp(original.Address);

    // A Mac can already be playing while Windows still holds the old ACL. Two missed
    // replies are not a disconnect. Wait for the real link loss or abandon on late traffic.
    internal async Task<bool> WaitForStaleLinkAsync(AapSession pair, long stamp, CancellationToken ct)
    {
        ulong address = pair.Address;
        var down = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLink(ulong id, bool up)
        {
            if (id == address && !up) down.TrySetResult();
        }
        LinkChanged += OnLink;
        try
        {
            if (!IsLinkUp(address)) down.TrySetResult();
            if (!await pair.WaitForLossAsync(stamp, down.Task, ct)) return false;
            return !_disposed && !ct.IsCancellationRequested && !IsLinkUp(address)
                && (Session == null || Session == pair);
        }
        finally
        {
            LinkChanged -= OnLink;
        }
    }
}
