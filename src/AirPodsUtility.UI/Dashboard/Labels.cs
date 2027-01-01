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
        ["Name"] = "device.name",
        ["Forget This Device…"] = "device.forget",
        ["Connect to This PC"] = "device.connectPC",
        ["Automatic Head Detection"] = "device.automaticHead",
        ["Hearing Health"] = "device.hearingHealth",
        ["Press and Hold to Cycle Between"] = "device.holdCycle",
        ["Battery"] = "device.battery",
        ["Model Name"] = "device.modelName",
        ["Model Number"] = "device.modelNumber",
        ["Serial Number"] = "device.serialNumber",
        ["Version"] = "device.version",
        ["Automatically"] = "device.automatically",
        ["Pause Media When Falling Asleep"] = "device.pauseMediaWhenFallingAsleep",
        ["Spatial Audio"] = "device.spatialAudio",
        ["Left"] = "device.left",
        ["Right"] = "device.right",
        ["Press and Hold"] = "device.pressAndHold",
        ["Call Controls"] = "device.callControls",
        ["Answer Call"] = "device.answerCall",
        ["Press Once"] = "device.pressOnce",
        ["Press Twice"] = "device.pressTwice",
        ["Mute & Unmute"] = "device.muteUnmute",
        ["End Call"] = "device.endCall",
        ["Accessibility"] = "device.accessibility",
        ["Noise Control"] = "device.noiseControl",
        ["Volume Control"] = "device.volumeControl",
        ["Optimized Charge Limit"] = "device.optimizedChargeLimit",
        ["Charging Notifications"] = "device.chargingNotifications",
        ["Cancel"] = "device.cancel",
        ["Done"] = "device.done",
        ["Off"] = "nc.off",
        ["Adaptive"] = "nc.adaptive",
        ["Transparency"] = "nc.transparency",
        ["Noise Cancellation"] = "nc.noiseCancellation",
        ["Disconnect"] = "home.disconnect",
        ["Adjusts the volume of media in response to your environment."] = "features.personalizedVolumeDesc",
        ["Lowers media volume and reduces background noise when you start speaking to other people."] = "features.conversationDesc",
        ["When this is On, AirPods listening modes will include an Off option. Your hearing is not protected when the listening mode is set to Off."] = "features.allowOffDesc",
        ["Receive notifications reminding you to charge your AirPods when the battery is low and when your AirPods have fully charged."] = "device.chargeAlerts",
        ["Always Left AirPod"] = "device.micLeft",
        ["Always Right AirPod"] = "device.micRight",
        ["Automatically Switch AirPods"] = "device.micAuto",
        ["When Last Connected to This PC"] = "device.lastConnected",
    };

    private static readonly Dictionary<string, string> Chinese = new()
    {
        ["Adjust the speed required to press two or three times on your AirPods."] = "调整在 AirPods 上按两下或三下所需的速度。",
        ["Adjust the duration required to press and hold on your AirPods."] = "调整按住 AirPods 所需的时长。",
        ["Allow AirPods to be put in noise cancellation mode when only one AirPod is in your ear."] = "仅佩戴一只 AirPod 时，也允许开启降噪模式。",
        ["To prevent unintended volume adjustments, select preferred wait time between swipes."] = "选择两次轻扫之间的等待时间，防止意外调整音量。",
        ["Adjust the tone volume of sound effects played by AirPods."] = "调整 AirPods 播放的音效音量。",
        ["Welcome"] = "欢迎",
        ["Quit Application"] = "退出应用",
        ["Hotkeys, status overlays, and microphone processing will stop."] = "退出后，快捷键、状态悬浮窗和麦克风处理将停止。",
        ["Quit the app?"] = "退出应用？",
        ["Hotkeys, status overlays, and microphone processing will stop until you reopen the app."] = "重新打开应用前，快捷键、状态悬浮窗和麦克风处理将不可用。",
        ["Debug log"] = "调试日志",
        ["Open log folder"] = "打开日志文件夹",
        ["Debug"] = "调试",
        ["Info"] = "信息",
        ["Warning"] = "警告",
        ["Error"] = "错误",
        ["Windows couldn’t adjust the volume."] = "Windows 无法调节音量。",
        ["Couldn’t open the log folder."] = "无法打开日志文件夹。",
        ["Welcome to AirPods Utility"] = "欢迎使用 AirPods Utility",
        ["Pair your AirPods in Windows Bluetooth settings to get started."] = "在 Windows 蓝牙设置中配对 AirPods，即可开始使用。",
        ["Open Bluetooth Settings"] = "打开蓝牙设置",
        ["Audio & Routing"] = "音频与路由",
        ["Fixed"] = "固定",
        ["Head Tracked"] = "头部跟踪",
        ["Controls & Gestures"] = "控制与手势",
        ["Additional Connection Notifications"] = "额外连接通知",
        ["Show when your AirPods are connecting or have disconnected. Also show device switches when no audio is playing."] = "AirPods 正在连接或已断开时显示通知。未播放音频时，也会显示设备切换通知。",
        ["Turning Seamless Connection on or off takes effect the next time you connect."] = "启用或停用无缝连接将在下次连接时生效。",
        ["Back"] = "返回", ["Advanced"] = "高级", ["Open"] = "打开",
        ["Volume"] = "音量",
        ["Forget This Device?"] = "忽略此设备？",
        ["Forget"] = "忽略",
        ["This will remove the pairing from this PC."] = "将从这台电脑移除此设备的配对。",
        ["Audio"] = "音频",
        ["Equalizer"] = "均衡器",
        ["Low"] = "低频",
        ["Mid"] = "中频",
        ["High"] = "高频",
        ["Audio Accessibility Settings"] = "音频辅助功能设置",
        ["Volume Swipe"] = "轻扫调整音量",
        ["Time Between Swipes"] = "轻扫间隔",
        ["Default"] = "默认",
        ["Longer"] = "较长",
        ["Longest"] = "最长",
        ["Connect to view these settings."] = "连接后查看这些设置。",
        ["Adjust the volume of media and calls by swiping up or down on the Touch control of AirPods Pro."] = "在 AirPods Pro 的触控区域上下轻扫来调整媒体和通话音量。",
        ["This setting is always on when Seamless Connection is on."] = "开启无缝连接时，此选项始终启用。",
        ["Prevent Startup Connections"] = "阻止启动时自动连接",
        ["Keep your PC from connecting automatically when it starts up or you turn on Bluetooth."] = "启动电脑或打开蓝牙时，不自动连接这副 AirPods。",
        ["Seamless Connection"] = "无缝连接", ["Standard"] = "标准", ["Active"] = "主动",
        ["Your AirPods switch between connected devices when you play audio. In Active mode, this PC can also reconnect when you start playback."] = "播放音频时，AirPods 会在已连接的设备之间切换。选择“主动”后，在这台电脑上开始播放时还可自动重新连接。",
        ["Listening Modes"] = "聆听模式", ["Listening Mode Cycle"] = "循环切换聆听模式",
        ["Microphone Modes"] = "麦克风模式", ["Microphone Mode Cycle"] = "循环切换麦克风模式",
        ["Listening Mode Button"] = "聆听模式按钮",
        ["Expand"] = "展开", ["Collapse"] = "收起", ["Taken"] = "已占用", ["Conflict"] = "冲突",
        ["Hide Tray Icon"] = "隐藏托盘图标", ["Status Overlay"] = "状态悬浮窗", ["Position"] = "位置", ["Preview"] = "预览", ["Show preview"] = "显示预览",
        ["Follow Taskbar"] = "跟随任务栏", ["Top left"] = "左上角", ["Top center"] = "顶部居中", ["Top right"] = "右上角",
        ["Bottom left"] = "左下角", ["Bottom center"] = "底部居中", ["Bottom right"] = "右下角",
        ["Appearance"] = "外观", ["Restart required"] = "需要重新启动", ["Restart"] = "重新启动",
        ["Restart the app to change the language."] = "重启应用后更改生效。",
        ["Settings"] = "设置",
        ["General"] = "通用", ["System"] = "系统",
        ["Quit"] = "退出",
        ["Type a hotkey"] = "输入快捷键",
        ["No paired AirPods"] = "没有已配对的 AirPods",
        ["Press keys…"] = "请按下组合键…",
        ["This shortcut conflicts with another action."] = "该快捷键与其他操作冲突。",
    };

    private static readonly Dictionary<string, string> German = new()
    {
        ["Adjust the speed required to press two or three times on your AirPods."] = "Passe die Geschwindigkeit für zwei- oder dreimaliges Drücken an.",
        ["Adjust the duration required to press and hold on your AirPods."] = "Passe an, wie lange du die AirPods gedrückt halten musst.",
        ["Allow AirPods to be put in noise cancellation mode when only one AirPod is in your ear."] = "Erlaube die Geräuschunterdrückung, wenn du nur einen AirPod trägst.",
        ["To prevent unintended volume adjustments, select preferred wait time between swipes."] = "Wähle die Wartezeit zwischen Streichgesten, um ungewollte Lautstärkeänderungen zu vermeiden.",
        ["Adjust the tone volume of sound effects played by AirPods."] = "Passe die Lautstärke der von den AirPods wiedergegebenen Töne an.",
        ["Welcome"] = "Willkommen",
        ["Quit Application"] = "App beenden",
        ["Hotkeys, status overlays, and microphone processing will stop."] = "Beim Beenden werden Tastenkombinationen, Statusanzeigen und die Mikrofonverarbeitung deaktiviert.",
        ["Quit the app?"] = "App beenden?",
        ["Hotkeys, status overlays, and microphone processing will stop until you reopen the app."] = "Tastenkombinationen, Statusanzeigen und die Mikrofonverarbeitung sind erst nach erneutem Öffnen der App verfügbar.",
        ["Debug log"] = "Debugprotokoll",
        ["Open log folder"] = "Protokollordner öffnen",
        ["Debug"] = "Debug",
        ["Info"] = "Info",
        ["Warning"] = "Warnung",
        ["Error"] = "Fehler",
        ["Windows couldn’t adjust the volume."] = "Windows konnte die Lautstärke nicht ändern.",
        ["Couldn’t open the log folder."] = "Protokollordner konnte nicht geöffnet werden.",
        ["Welcome to AirPods Utility"] = "Willkommen bei AirPods Utility",
        ["Pair your AirPods in Windows Bluetooth settings to get started."] = "Kopple deine AirPods in den Bluetooth-Einstellungen von Windows.",
        ["Open Bluetooth Settings"] = "Bluetooth-Einstellungen öffnen",
        ["Audio & Routing"] = "Audio und Routing",
        ["Fixed"] = "Fixiert",
        ["Head Tracked"] = "Kopferfassung",
        ["Controls & Gestures"] = "Steuerung und Gesten",
        ["Additional Connection Notifications"] = "Weitere Verbindungsmitteilungen",
        ["Show when your AirPods are connecting or have disconnected. Also show device switches when no audio is playing."] = "Beim Verbinden und Trennen sowie beim Gerätewechsel ohne laufende Wiedergabe benachrichtigen.",
        ["Turning Seamless Connection on or off takes effect the next time you connect."] = "Das Ein- oder Ausschalten wird bei der nächsten Verbindung wirksam.",
        ["Back"] = "Zurück", ["Advanced"] = "Erweitert", ["Open"] = "Öffnen",
        ["Volume"] = "Lautstärke",
        ["Forget This Device?"] = "Dieses Gerät ignorieren?",
        ["Forget"] = "Ignorieren",
        ["This will remove the pairing from this PC."] = "Die Kopplung mit diesem PC wird aufgehoben.",
        ["Audio"] = "Audio",
        ["Equalizer"] = "Equalizer",
        ["Low"] = "Tiefen",
        ["Mid"] = "Mitten",
        ["High"] = "Höhen",
        ["Audio Accessibility Settings"] = "Audio-Bedienungshilfen",
        ["Volume Swipe"] = "Lautstärke durch Streichen",
        ["Time Between Swipes"] = "Zeit zwischen Streichgesten",
        ["Default"] = "Standard",
        ["Longer"] = "Länger",
        ["Longest"] = "Am längsten",
        ["Connect to view these settings."] = "Zum Anzeigen dieser Einstellungen verbinden.",
        ["Adjust the volume of media and calls by swiping up or down on the Touch control of AirPods Pro."] = "Streiche auf der Touch-Steuerung der AirPods Pro nach oben oder unten, um die Lautstärke für Medien und Anrufe anzupassen.",
        ["This setting is always on when Seamless Connection is on."] = "Für die nahtlose Verbindung erforderlich.",
        ["Prevent Startup Connections"] = "Verbindung beim Start verhindern",
        ["Keep your PC from connecting automatically when it starts up or you turn on Bluetooth."] = "Windows stellt beim Start oder Aktivieren von Bluetooth keine Verbindung zu diesen AirPods her.",
        ["Seamless Connection"] = "Nahtlose Verbindung", ["Standard"] = "Standard", ["Active"] = "Aktiv",
        ["Your AirPods switch between connected devices when you play audio. In Active mode, this PC can also reconnect when you start playback."] = "Bei Wiedergabe zwischen zwei verbundenen Geräten wechseln. „Aktiv“ verbindet diesen PC bei der Wiedergabe auch nach dem Wechsel zu einem dritten Gerät erneut.",
        ["Listening Modes"] = "Hörmodi", ["Listening Mode Cycle"] = "Hörmodus wechseln",
        ["Microphone Modes"] = "Mikrofonmodi", ["Microphone Mode Cycle"] = "Mikrofonmodus wechseln",
        ["Listening Mode Button"] = "Hörmodustaste", ["Expand"] = "Erweitern", ["Collapse"] = "Reduzieren",
        ["Taken"] = "Belegt", ["Conflict"] = "Konflikt", ["Type a hotkey"] = "Tastenkombination eingeben",
        ["Press keys…"] = "Tasten drücken…", ["No paired AirPods"] = "Keine gekoppelten AirPods",
        ["This shortcut conflicts with another action."] = "Diese Tastenkombination ist bereits belegt.",
        ["Appearance"] = "Darstellung", ["Restart required"] = "Neustart erforderlich", ["Restart"] = "Neu starten",
        ["Restart the app to change the language."] = "App neu starten, um Änderungen zu übernehmen.",
        ["Settings"] = "Einstellungen", ["General"] = "Allgemein",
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
        foreach (var item in NavigationItems)
            if (item.Tag is string key && !key.StartsWith("Device/", StringComparison.Ordinal)) item.Content = T(key);
        Root.FlowDirection = Data.B("rtl") ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
    }
}
