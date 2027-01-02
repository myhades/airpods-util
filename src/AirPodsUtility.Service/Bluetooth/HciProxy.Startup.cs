using System.Buffers.Binary;

namespace AirPodsUtility.Service;

internal sealed partial class HciProxy
{
    private readonly StartupPages _startupPages = new();
    private bool? _pendingPageScan;

    internal void ConnectIntent(ulong address, object owner, bool active)
    {
        lock (_gate)
        {
            if (active) _startupPages.BeginConnect(address, owner);
            else _startupPages.EndConnect(address, owner);
        }
    }

    // Called on the ordered USB control queue. Complete the HCI command locally
    // without touching the controller or its (possibly partial) event stream.
    internal bool FilterStartupCommand(ReadOnlySpan<byte> command)
    {
        if (command.Length < 3 || command.Length != command[2] + 3) return false;
        ushort op = BinaryPrimitives.ReadUInt16LittleEndian(command);
        if (op is not (0x0405 or 0x0419 or 0x0C1A)) return false;
        lock (_gate)
        {
            if (op == 0x0C1A)
            {
                if (command.Length == 4) _pendingPageScan = (command[3] & 2) != 0;
                return false;
            }
            long now = Environment.TickCount64;
            if (!_startupPages.ShouldObserve(now) || command.Length != (op == 0x0405 ? 16 : 13)) return false;
            ulong address = ReadAddress(command[3..]);
            bool eligible = FindLinkLocked(address) == null &&
                DeviceIdentity.ProtectStartup(address);
            if (!_startupPages.Skip(address, op == 0x0419, eligible, now)) return false;
            Log.Info("boot", $"{address:X12}: suppressed startup 0x{op:X4}");
            Volatile.Write(ref _commandSentAt, 0);
            _eventsOut.Add([0x0F, 4, 0x0C, 1, (byte)op, (byte)(op >> 8)]);
            _wakeInput?.Invoke(true);
            return true;
        }
    }

    private void ObserveStartupLocked(ReadOnlySpan<byte> e)
    {
        long now = Environment.TickCount64;
        switch (e[0])
        {
            case 0x0E when e.Length >= 6 && BinaryPrimitives.ReadUInt16LittleEndian(e[3..]) == 0x0C1A:
                if (e[5] == 0 && _pendingPageScan is bool scan) _startupPages.Scan(scan, now);
                _pendingPageScan = null;
                break;
            case 0x03 when e.Length >= 13 && e[11] == 1:
                _startupPages.Complete(ReadAddress(e[5..]), now, e[2]);
                break;
            case 0x07 when e.Length >= 9:
                _startupPages.CompleteName(ReadAddress(e[3..]), now, e[2]);
                break;
            case 0x0F when e.Length >= 6 && e[2] != 0 && BinaryPrimitives.ReadUInt16LittleEndian(e[4..]) == 0x0419:
                _startupPages.CancelName();
                break;
            case 0x04 when e.Length >= 12 && e[11] == 1:
                _startupPages.End();
                break;
            case 0x0F when e.Length >= 6 && e[2] != 0 && BinaryPrimitives.ReadUInt16LittleEndian(e[4..]) == 0x0405:
                _startupPages.End();
                break;
        }
    }
}
