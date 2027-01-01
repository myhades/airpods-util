using System.Runtime.InteropServices;

namespace AirPodsUtility.Host.Ui;

/// <summary>
/// Hidden message window for system broadcasts and global shortcuts.
/// </summary>
internal sealed partial class HostWindow : NativeWindow, IDisposable
{
    // GUID_SESSION_USER_PRESENCE. First notification is a baseline, not a wake.
    private static readonly Guid Presence = new("3c0f4548-c03f-4c4d-b9f2-237ede686376");
    private readonly nint _presence;
    private readonly Action<byte> _activity;
    private readonly Core.HostActivity _input = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private bool _available = true;
    private byte _score;

    [LibraryImport("user32.dll")]
    private static partial int GetLastInputInfo(ref ulong info);

    private void SampleInput()
    {
        // LASTINPUTINFO contains two DWORDs. Never inspect key or pointer data.
        ulong info = 8;
        if (GetLastInputInfo(ref info) == 0) return;
        long now = Environment.TickCount64;
        uint age = unchecked((uint)now - (uint)(info >> 32));
        if (age > int.MaxValue) return;
        byte score = _input.Sample(now, age, _available);
        if (score == _score) return;
        Core.HostActivity.Score = _score = score;
        _activity(score);
    }

    [LibraryImport("user32.dll")]
    private static partial nint RegisterPowerSettingNotification(nint window, in Guid setting, uint flags);
    [LibraryImport("user32.dll")]
    private static partial int UnregisterPowerSettingNotification(nint registration);

    private const int SpiSetWorkArea = 0x002F;

    private readonly Action _colorsChanged;
    private readonly Action _displayChanged;
    private readonly Action<int> _hotKey;
    private readonly HashSet<int> _registered = [];

    public HostWindow(Action colorsChanged, Action displayChanged, Action<int> hotKey, Action<byte> activity)
    {
        _colorsChanged = colorsChanged;
        _displayChanged = displayChanged;
        _hotKey = hotKey;
        _activity = activity;
        CreateHandle(new CreateParams { Caption = "AirPods Utility", Style = NativeUi.WsPopup, ExStyle = NativeUi.WsExToolWindow });
        _presence = RegisterPowerSettingNotification(Handle, in Presence, 0);
        _timer.Tick += (_, _) => SampleInput();
        SampleInput();
        _timer.Start();
    }

    /// <summary>False when Windows or another app already has the shortcut. Auto-repeat never fires it again.</summary>
    public bool Register(int id, uint modifiers, uint vk)
    {
        if (_registered.Contains(id))
        {
            return true;
        }
        if (!NativeUi.RegisterHotKey(Handle, id, modifiers | NativeUi.ModNoRepeat, vk))
        {
            return false;
        }
        _registered.Add(id);
        return true;
    }

    public void Unregister(int id)
    {
        if (_registered.Remove(id))
        {
            NativeUi.UnregisterHotKey(Handle, id);
        }
    }

    public void Dispose()
    {
        foreach (int id in _registered)
        {
            NativeUi.UnregisterHotKey(Handle, id);
        }
        _timer.Dispose();
        _registered.Clear();
        if (_presence != 0) UnregisterPowerSettingNotification(_presence);
        DestroyHandle();
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case NativeUi.WmSettingChange when m.WParam == SpiSetWorkArea:
            case NativeUi.WmDisplayChange:
            case NativeUi.WmDpiChanged:
                _displayChanged();
                break;
            case NativeUi.WmSettingChange when m.LParam != 0 && Marshal.PtrToStringUni(m.LParam) == "ImmersiveColorSet":
            case NativeUi.WmDwmColorizationColorChanged:
                _colorsChanged();
                break;
            case 0x218 when m.WParam == 0x8013 && m.LParam != 0: // WM_POWERBROADCAST, PBT_POWERSETTINGCHANGE
                if (Marshal.PtrToStructure<Guid>(m.LParam) == Presence && Marshal.ReadInt32(m.LParam, 16) == 4)
                {
                    _available = Marshal.ReadInt32(m.LParam, 20) == 0;
                    SampleInput();
                }
                break;
            case NativeUi.WmHotKey:
                _hotKey((int)m.WParam);
                break;
        }
        base.WndProc(ref m);
    }
}
