using AirPodsUtility.Host.Core;

namespace AirPodsUtility.Host.Ui;

internal sealed partial class TrayApp
{
    private readonly System.Windows.Forms.Timer _updateTimer = new() { Interval = 3600000 };
    private AppRelease? _release;
    private bool _checkingUpdates, _manualCheck;
    private string? _updateStatus;
    private CancellationTokenSource? _download;

    private void CheckIfDue()
    {
        var last = _prefs.LastUpdateCheck;
        var due = _prefs.UpdateInterval switch
        {
            "daily" => last.AddDays(1),
            "weekly" => last.AddDays(7),
            "monthly" => last.AddMonths(1),
            _ => DateTimeOffset.MaxValue
        };
        if (DateTimeOffset.UtcNow >= due) CheckUpdates(false);
    }

    private async void CheckUpdates(bool manual)
    {
        if (_download != null || _exiting || (!manual && _checkingUpdates)) return;
        _manualCheck |= manual;
        if (manual && MainLive) PostMain("{\"type\":\"checkingUpdates\"}");
        if (_checkingUpdates) return;
        _checkingUpdates = true;
        try
        {
            string channel;
            do
            {
                channel = _prefs.UpdateChannel;
                _release = await AppRelease.Latest(channel == "beta");
            } while (!_exiting && channel != _prefs.UpdateChannel && (_manualCheck || _prefs.UpdateInterval != "off"));
            if (_exiting || (!_manualCheck && _prefs.UpdateInterval == "off")) return;
            SavePrefs(_prefs with { LastUpdateCheck = DateTimeOffset.UtcNow });
            Log.Info("updates", $"Channel={channel}, result={_release?.Tag ?? "current"}");
            if (_manualCheck || _release != null)
            {
                _updateStatus = _release == null ? "current" : "available";
                if (!_manualCheck) ShowMain();
                SendUpdateStatus();
            }
        }
        catch (Exception ex)
        {
            Log.Warn("updates", $"Check failed: {ex.Message}");
            if (_manualCheck && MainLive) { _updateStatus = "failed"; SendUpdateStatus(); }
        }
        finally { _checkingUpdates = _manualCheck = false; }
    }

    private void SendUpdateStatus()
    {
        if (!MainLive || _updateStatus == null) return;
        var w = _writer.Begin("updateStatus");
        w.WriteString("status", _updateStatus);
        w.WriteString("version", _release?.Tag);
        PostMain(_writer.End());
        _updateStatus = null;
    }

    private async void InstallUpdate(string? tag)
    {
        if (_download != null) return;
        if (_release is not { } release || release.Tag != tag || _checkingUpdates)
        {
            _updateStatus = "failed";
            SendUpdateStatus();
            return;
        }
        using var cancel = new CancellationTokenSource();
        _download = cancel;
        try
        {
            await release.Install(new Progress<int>(value =>
            {
                if (_download != cancel || !MainLive) return;
                var w = _writer.Begin("updateProgress");
                w.WriteNumber("value", value);
                PostMain(_writer.End());
            }), cancel.Token);
            Log.Info("updates", $"Started installer for {tag}");
        }
        catch (Exception ex)
        {
            if (_exiting || cancel.IsCancellationRequested) return;
            Log.Warn("updates", $"Installation did not start: {ex.Message}");
            if (MainLive) { _updateStatus = "downloadFailed"; SendUpdateStatus(); }
        }
        finally { _download = null; }
    }
}
