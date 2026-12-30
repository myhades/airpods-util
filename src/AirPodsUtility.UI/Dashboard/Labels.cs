namespace AirPodsUtility;

// Reuse localized strings wherever the native shell exposes an existing control.
public sealed partial class Dashboard
{
    private static readonly Dictionary<string, string> Keys = new()
    {
        ["Microphone"] = "mic.title", ["Hotkeys"] = "hotkeys.title",
        ["Start with Windows"] = "windows.startup",
        ["Theme"] = "windows.theme", ["Language"] = "lang.title", ["Automatic Ear Detection"] = "features.ear",
        ["Conversation Awareness"] = "features.conversation", ["Personalized Volume"] = "features.personalizedVolume",
        ["Off Listening Mode"] = "features.allowOff", ["Noise Cancellation with One AirPod"] = "features.oneBud",
        ["Lower Media Volume To"] = "features.duck",
        ["Hearing Aid"] = "features.hearingAid", ["Press Speed"] = "controls.pressSpeed",
        ["Press and Hold Duration"] = "controls.holdDuration", ["Tone Volume"] = "controls.tone",
        ["Listening Mode"] = "nc.title", ["Press and Hold AirPods"] = "stem.title",
        ["Low Audio Latency"] = "windows.latency", ["Low Microphone Latency"] = "windows.latencyMic",
        ["HD Voice"] = "windows.hdVoice", ["Disable Hands-Free Audio"] = "windows.handsFree",
        ["Microphone Mode"] = "mic.mode",
    };

    private static readonly Dictionary<string, string> Chinese = new()
    {
        ["Seamless Connection"] = "无缝连接", ["Standard"] = "标准", ["Active"] = "主动",
        ["Switch audio between two connected devices when playback starts. Active also reconnects this PC when you play media after switching to a third device."] = "开始播放时，在两台已连接的设备间切换音频。选择“主动”后，即使已切到第三台设备，在此电脑播放媒体时也会自动重新连接。",
        ["Listening Modes"] = "聆听模式", ["Listening Mode Cycle"] = "循环切换聆听模式",
        ["Microphone Modes"] = "麦克风模式", ["Microphone Mode Cycle"] = "循环切换麦克风模式",
        ["Listening Mode Button"] = "聆听模式按钮", ["Automatic Head Detection"] = "自动头部检测",
        ["Expand"] = "展开", ["Collapse"] = "收起", ["Taken"] = "已占用", ["Conflict"] = "冲突",
        ["Hide Tray Icon"] = "隐藏托盘图标", ["Status Overlay"] = "状态悬浮窗", ["Position"] = "位置", ["Preview"] = "预览", ["Show preview"] = "显示预览",
        ["Follow Taskbar"] = "跟随任务栏", ["Top left"] = "左上角", ["Top center"] = "顶部居中", ["Top right"] = "右上角",
        ["Bottom left"] = "左下角", ["Bottom center"] = "底部居中", ["Bottom right"] = "右下角",
        ["Appearance"] = "外观", ["Restart required"] = "需要重新启动", ["Restart"] = "重新启动",
        ["Restart application to apply changes."] = "重启应用后更改生效。",
        ["Headphones"] = "耳机",
        ["Settings"] = "设置",
        ["General"] = "通用", ["System"] = "系统",
        ["Quit"] = "退出", ["Quit AirPods Utility?"] = "退出 AirPods Utility？",
        ["Cancel"] = "取消", ["Type a hotkey"] = "输入快捷键",
        ["The app and its background process will close. Hotkeys, pop-ups and microphone processing will stop. Your startup setting will stay the same."] =
            "应用和后台进程将关闭，快捷键、弹窗和麦克风处理将停止。下次登录时仍按当前自启动设置运行。",
        ["No paired AirPods"] = "没有已配对的 AirPods",
        ["Press keys…"] = "请按下组合键…",
        ["This shortcut conflicts with another action."] = "该快捷键与其他操作冲突。",
    };

    private static readonly Dictionary<string, string> German = new()
    {
        ["Seamless Connection"] = "Nahtlose Verbindung", ["Standard"] = "Standard", ["Active"] = "Aktiv",
        ["Switch audio between two connected devices when playback starts. Active also reconnects this PC when you play media after switching to a third device."] = "Bei Wiedergabe zwischen zwei verbundenen Geräten wechseln. „Aktiv“ verbindet diesen PC bei der Wiedergabe auch nach dem Wechsel zu einem dritten Gerät erneut.",
        ["Listening Modes"] = "Hörmodi", ["Listening Mode Cycle"] = "Hörmodus wechseln",
        ["Microphone Modes"] = "Mikrofonmodi", ["Microphone Mode Cycle"] = "Mikrofonmodus wechseln",
        ["Listening Mode Button"] = "Hörmodustaste", ["Automatic Head Detection"] = "Automatische Kopferkennung", ["Expand"] = "Erweitern", ["Collapse"] = "Reduzieren",
        ["Taken"] = "Belegt", ["Conflict"] = "Konflikt", ["Type a hotkey"] = "Tastenkombination eingeben",
        ["Press keys…"] = "Tasten drücken…", ["No paired AirPods"] = "Keine gekoppelten AirPods",
        ["Quit AirPods Utility?"] = "AirPods Utility beenden?",
        ["The app and its background process will close. Hotkeys, pop-ups and microphone processing will stop. Your startup setting will stay the same."] =
            "Die App und ihr Hintergrundprozess werden beendet. Tastenkombinationen, Einblendungen und Mikrofonverarbeitung werden deaktiviert. Die Autostart-Einstellung bleibt erhalten.",
        ["This shortcut conflicts with another action."] = "Diese Tastenkombination ist bereits belegt.",
        ["Appearance"] = "Darstellung", ["Restart required"] = "Neustart erforderlich", ["Restart"] = "Neu starten",
        ["Restart application to apply changes."] = "App neu starten, um Änderungen zu übernehmen.",
        ["Cancel"] = "Abbrechen", ["Headphones"] = "Kopfhörer", ["Settings"] = "Einstellungen", ["General"] = "Allgemein",
        ["Quit"] = "Beenden", ["Preview"] = "Vorschau", ["Show preview"] = "Vorschau anzeigen", ["Status Overlay"] = "Statusanzeige",
        ["Hide Tray Icon"] = "Symbol im Infobereich ausblenden", ["Follow Taskbar"] = "Taskleiste folgen",
        ["Top left"] = "Oben links", ["Top center"] = "Oben mittig", ["Top right"] = "Oben rechts",
        ["Bottom left"] = "Unten links", ["Bottom center"] = "Unten mittig", ["Bottom right"] = "Unten rechts"
    };

    private string? Description(string title)
    {
        if (title == "Theme") return null;
        if (Keys.TryGetValue(title, out string? key) && Data["labels"].S(key + "Desc") is { Length: > 0 } text
            && title is not ("Hotkeys" or "Microphone"))
            return text;
        if (Data.S("lang") == "de-DE") return title switch
        {
            "Start with Windows" => "Bei der Anmeldung im Hintergrund starten.",
            "Hide Tray Icon" => "Das App-Symbol im Infobereich der Taskleiste ausblenden.",
            "Status Overlay" => "Statusänderungen und Warnungen bei niedrigem Akkustand anzeigen.",
            "Microphone" => Local("mic.sideDesc", "Das Mikrofon für die Spracheingabe auswählen."),
            "Listening Mode Button" or "Press and Hold AirPods" => "Wähle die Hörmodi aus, zwischen denen du wechseln möchtest.",
            _ => null
        };
        bool zh = Data.S("lang") == "zh-CN";
        return title switch
        {
            "Start with Windows" => zh ? "登录时在后台启动。" : "Run in the background when you sign in.",
            "Hide Tray Icon" => zh ? "在任务栏通知区域隐藏应用图标。" : "Hide the app icon in the taskbar notification area.",
            "Status Overlay" => zh ? "显示状态变化和低电量提醒。" : "Show status changes and low battery alerts.",
            "Microphone" => Local("mic.sideDesc", "Choose which AirPod picks up your voice."),
            "Listening Mode Button" or "Press and Hold AirPods" => zh ? "选择要切换的聆听模式。" : "Choose which listening modes to cycle through.",
            _ => null
        };
    }

    private string Local(string key, string fallback) => Data["labels"].S(key) is { Length: > 0 } value ? value : fallback;
    private string T(string title)
    {
        if (Data.S("lang").StartsWith("en", StringComparison.OrdinalIgnoreCase)) return title;
        if (Keys.TryGetValue(title, out var key)) return Local(key, title);
        if (Data.S("lang") == "de-DE") return German.GetValueOrDefault(title, title);
        return Data.S("lang") == "zh-CN" ? Chinese.GetValueOrDefault(title, title) : title;
    }

    private void Relabel()
    {
        QuitItem.Content = T("Quit");
        foreach (var item in Rail.MenuItems.OfType<NavigationViewItem>())
            item.Content = T((string)item.Tag);
        Root.FlowDirection = Data.B("rtl") ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
    }
}
