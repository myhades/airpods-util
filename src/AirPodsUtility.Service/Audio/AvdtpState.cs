namespace AirPodsUtility.Service;

/// <summary>Windows' view and the AirPods' real state of the A2DP stream on one link.</summary>
internal sealed class AvdtpState
{
    public byte LocalSeid;
    public ushort SignalLocal;
    public ushort SignalRemote;
    public ushort MediaRemote;
    public ushort MediaLocal;
    public long MediaOpenedAt;
    /// <summary>ACP SEID of the stream (the AirPods' sink endpoint).</summary>
    public byte Seid;
    // A Windows START can be acknowledged while the sink is suspended.
    // Voice holds can also leave only the sink draining. Keep both facts.
    private enum Stream { Idle, WindowsOnly, Both, Draining }
    private Stream _stream;
    public bool Streaming => _stream is Stream.Both or Stream.Draining;
    public bool WindowsStreaming => _stream is Stream.Both or Stream.WindowsOnly;
    public void WindowsStart() => _stream = Streaming ? Stream.Both : Stream.WindowsOnly;
    public void WindowsStop() => _stream = Streaming ? Stream.Draining : Stream.Idle;
    public void StopStream(bool hold = false) => _stream = hold ? Stream.WindowsOnly : Stream.Idle;
    public void SinkChanged(bool active) => _stream = WindowsStreaming
        ? (active ? Stream.Both : Stream.WindowsOnly) : (active ? Stream.Draining : Stream.Idle);

    public long LastMediaAt = -1000;
    public int LastWindowsLabel;
    public byte OwnSignal;
    /// <summary>Transaction label of our command waiting for its answer, -1 when none.</summary>
    public int OwnLabel = -1;
    /// <summary>Our commands sent so far, so a timeout only acts for the command it was started for.</summary>
    public int OwnSent;
}
