namespace AirPodsUtility;

// Keep independent snapshots for the active session and the list of paired devices.
internal sealed class DeviceModel
{
    internal JsonObject Data { get; private set; } = new();
    internal IEnumerable<JsonObject> Devices => Data.Rows("devices");
    internal JsonObject? Attached => Devices.FirstOrDefault(d => d.S("id") == Data.S("attached"));
    internal JsonObject? Session => Data["state"] as JsonObject;

    internal void Update(JsonObject message)
    {
        switch (message.S("type"))
        {
            case "init": Data = message; break;
            case "hostSettings":
                var device = Devices.FirstOrDefault(d => d.S("id") == message.S("id"));
                if (device != null) Merge(device, message);
                break;
            case "settings": Merge(Session, message["settings"] as JsonObject); break;
            case "battery" or "ear" or "caps" or "checking" or "listeningMode" or "heartRate":
                Merge(Session, message);
                break;
            case "mic": Data["mic"] = message.S("status"); break;
            case "adapter": Data["adapterUnsupported"] = message.B("unsupported"); break;
            case "restart": Data["restartPending"] = message.B("pending"); break;
            default: Merge(Data, message); break;
        }
    }

    private static void Merge(JsonObject? target, JsonObject? changes)
    {
        if (target == null || changes == null) return;
        foreach (var (key, value) in changes)
            if (key != "type") target[key] = value?.DeepClone();
    }
}
