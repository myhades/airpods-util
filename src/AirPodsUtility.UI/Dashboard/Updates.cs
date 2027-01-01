using static AirPodsUtility.App;

namespace AirPodsUtility;

public sealed partial class Dashboard
{
    private Button? _checkButton;
    private bool _checkingUpdates;
    private ProgressBar? _updateProgress;
    private ContentDialog? _updateDialog;

    private string UpdateText(string key) => Local("updates." + key, key);

    private async void ShowUpdate(JsonObject message)
    {
        if (_dialog is { } busy)
        {
            if (busy == _updateDialog && _updateProgress != null)
            {
                _updateProgress = null;
                busy.Title = UpdateText("downloadFailed");
                busy.Content = UpdateText("retry");
                busy.CloseButtonText = UpdateText("close");
                busy.PrimaryButtonText = "";
                return;
            }
            if (busy == _updateDialog) return;
            void AfterClose(ContentDialog sender, ContentDialogClosedEventArgs args)
            {
                sender.Closed -= AfterClose;
                DispatcherQueue.TryEnqueue(() => ShowUpdate(message));
            }
            busy.Closed += AfterClose;
            return;
        }

        string status = message.S("status");
        string version = message.S("version");
        bool available = status == "available";
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme,
            Title = UpdateText(status),
            Content = available ? $"AirPods Utility {version}\n\n{UpdateText("warning")}" :
                status == "current" ? null : UpdateText("retry"),
            PrimaryButtonText = available ? UpdateText("install") : "",
            CloseButtonText = UpdateText(available ? "later" : "close"),
            DefaultButton = ContentDialogButton.Close
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            if (_updateProgress != null) return;
            _updateProgress = new ProgressBar { Maximum = 100, MinWidth = 280 };
            dialog.Title = UpdateText("downloading");
            dialog.Content = _updateProgress;
            dialog.PrimaryButtonText = "";
            dialog.CloseButtonText = T("Cancel");
            Send(new { type = "installUpdate", code = version });
        };
        _dialog = _updateDialog = dialog;
        try { await dialog.ShowAsync(); }
        finally
        {
            if (_updateProgress != null) Send(new { type = "cancelUpdate" });
            _updateProgress = null;
            _dialog = _updateDialog = null;
        }
    }
}
