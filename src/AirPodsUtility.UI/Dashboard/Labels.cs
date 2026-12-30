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
        ["Adjust the speed required to press two or three times on your AirPods."] = "调整在 AirPods 上按两下或三下所需的速度。",
        ["Adjust the duration required to press and hold on your AirPods."] = "调整按住 AirPods 所需的时长。",
        ["Allow AirPods to be put in noise cancellation mode when only one AirPod is in your ear."] = "仅佩戴一只 AirPod 时，也允许开启降噪模式。",
        ["To prevent unintended volume adjustments, select preferred wait time between swipes."] = "选择两次轻扫之间的等待时间，防止意外调整音量。",
        ["Adjust the tone volume of sound effects played by AirPods."] = "调整 AirPods 播放的音效音量。",
        ["Automatically Switch AirPods"] = "自动切换 AirPods", ["Always Left AirPod"] = "始终左耳", ["Always Right AirPod"] = "始终右耳",
        ["Devices"] = "设备",
        ["Audio & Routing"] = "音频与路由",
        ["Hearing Health"] = "听力健康",
        ["Controls & Gestures"] = "控制与手势",
        ["Accessibility"] = "辅助功能",
        ["Additional Connection Notifications"] = "额外连接通知",
        ["Show when AirPods are connecting or have disconnected."] = "在 AirPods 正在连接或已断开时显示通知。",
        ["Changes to or from Off take effect the next time you connect."] = "启用或停用无缝连接将在下次连接时生效。",
        ["Back"] = "返回", ["Advanced"] = "高级", ["Open"] = "打开", ["Charging Notifications"] = "充电通知",
        ["Receive notifications reminding you to charge your AirPods when the battery is low and when your AirPods have fully charged."] = "在 AirPods 电量低时收到充电提醒，并在 AirPods 充满电时收到通知。",
        ["Battery"] = "电池",
        ["Name"] = "名称",
        ["Volume"] = "音量",
        ["Model Name"] = "型号名称",
        ["Model Number"] = "型号号码",
        ["Serial Number"] = "序列号",
        ["Version"] = "版本",
        ["Forget This Device…"] = "忽略此设备…",
        ["Forget This Device?"] = "忽略此设备？",
        ["Forget"] = "忽略",
        ["Done"] = "完成",
        ["This will remove the pairing from this PC."] = "将从这台电脑移除此设备的配对。",
        ["Audio"] = "音频",
        ["Equalizer"] = "均衡器",
        ["Low"] = "低频",
        ["Mid"] = "中频",
        ["High"] = "高频",
        ["Pause Media When Falling Asleep"] = "入睡时暂停媒体",
        ["Press and Hold to Cycle Between"] = "按住以在以下模式之间切换",
        ["Call Controls"] = "通话控制",
        ["Answer Call"] = "接听电话",
        ["Mute & Unmute"] = "静音和取消静音",
        ["End Call"] = "结束通话",
        ["Press Once"] = "按一下",
        ["Press Twice"] = "按两下",
        ["Noise Control"] = "噪声控制",
        ["Audio Accessibility Settings"] = "音频辅助功能设置",
        ["Volume Control"] = "音量控制",
        ["Volume Swipe"] = "轻扫调整音量",
        ["Time Between Swipes"] = "轻扫间隔",
        ["Default"] = "默认",
        ["Longer"] = "较长",
        ["Longest"] = "最长",
        ["Optimized Charge Limit"] = "优化充电上限",
        ["Connect to view these settings."] = "连接后查看这些设置。",
        ["Adjusts the volume of media in response to your environment."] = "根据周围环境调整媒体音量。",
        ["Lowers media volume and reduces background noise when you start speaking to other people."] = "当你开始与他人交谈时，降低媒体音量并减少背景噪声。",
        ["When this is On, AirPods listening modes will include an Off option. Your hearing is not protected when the listening mode is set to Off."] = "开启后，AirPods 聆听模式将包含“关闭”选项。聆听模式设为“关闭”时，听力不会受到保护。",
        ["Adjust the volume of media and calls by swiping up or down on the Touch control of AirPods Pro."] = "在 AirPods Pro 的触控区域上下轻扫来调整媒体和通话音量。",
        ["AirPods can learn from your daily usage and determine when to charge to an optimized limit and when to allow for full charge. This limit adapts to your daily usage and preserves your battery lifespan over time."] = "AirPods 会学习你的日常使用习惯，决定何时充至优化上限及何时充满电。此上限会根据日常使用情况调整，以延长电池寿命。",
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
        ["Adjust the speed required to press two or three times on your AirPods."] = "Passe die Geschwindigkeit für zwei- oder dreimaliges Drücken an.",
        ["Adjust the duration required to press and hold on your AirPods."] = "Passe an, wie lange du die AirPods gedrückt halten musst.",
        ["Allow AirPods to be put in noise cancellation mode when only one AirPod is in your ear."] = "Erlaube die Geräuschunterdrückung, wenn du nur einen AirPod trägst.",
        ["To prevent unintended volume adjustments, select preferred wait time between swipes."] = "Wähle die Wartezeit zwischen Streichgesten, um ungewollte Lautstärkeänderungen zu vermeiden.",
        ["Adjust the tone volume of sound effects played by AirPods."] = "Passe die Lautstärke der von den AirPods wiedergegebenen Töne an.",
        ["Automatically Switch AirPods"] = "AirPods automatisch wechseln", ["Always Left AirPod"] = "Immer links", ["Always Right AirPod"] = "Immer rechts",
        ["Devices"] = "Geräte",
        ["Audio & Routing"] = "Audio und Routing",
        ["Hearing Health"] = "Hörgesundheit",
        ["Controls & Gestures"] = "Steuerung und Gesten",
        ["Accessibility"] = "Bedienungshilfen",
        ["Additional Connection Notifications"] = "Weitere Verbindungsmitteilungen",
        ["Show when AirPods are connecting or have disconnected."] = "Beim Verbinden und Trennen der AirPods benachrichtigen.",
        ["Changes to or from Off take effect the next time you connect."] = "Das Ein- oder Ausschalten wird bei der nächsten Verbindung wirksam.",
        ["Back"] = "Zurück", ["Advanced"] = "Erweitert", ["Open"] = "Öffnen", ["Charging Notifications"] = "Lademitteilungen",
        ["Receive notifications reminding you to charge your AirPods when the battery is low and when your AirPods have fully charged."] = "Erhalte eine Erinnerung, wenn die Batterie deiner AirPods fast leer ist, und eine Mitteilung, wenn die AirPods vollständig geladen sind.",
        ["Battery"] = "Batterie",
        ["Name"] = "Name",
        ["Volume"] = "Lautstärke",
        ["Model Name"] = "Modellname",
        ["Model Number"] = "Modellnummer",
        ["Serial Number"] = "Seriennummer",
        ["Version"] = "Version",
        ["Forget This Device…"] = "Dieses Gerät ignorieren…",
        ["Forget This Device?"] = "Dieses Gerät ignorieren?",
        ["Forget"] = "Ignorieren",
        ["Done"] = "Fertig",
        ["This will remove the pairing from this PC."] = "Die Kopplung mit diesem PC wird aufgehoben.",
        ["Audio"] = "Audio",
        ["Equalizer"] = "Equalizer",
        ["Low"] = "Tiefen",
        ["Mid"] = "Mitten",
        ["High"] = "Höhen",
        ["Pause Media When Falling Asleep"] = "Medien beim Einschlafen anhalten",
        ["Press and Hold to Cycle Between"] = "Zum Wechseln gedrückt halten",
        ["Call Controls"] = "Anrufsteuerung",
        ["Answer Call"] = "Anruf annehmen",
        ["Mute & Unmute"] = "Stummschalten und Stummschaltung aufheben",
        ["End Call"] = "Anruf beenden",
        ["Press Once"] = "Einmal drücken",
        ["Press Twice"] = "Zweimal drücken",
        ["Noise Control"] = "Geräuschkontrolle",
        ["Audio Accessibility Settings"] = "Audio-Bedienungshilfen",
        ["Volume Control"] = "Lautstärkeregelung",
        ["Volume Swipe"] = "Lautstärke durch Streichen",
        ["Time Between Swipes"] = "Zeit zwischen Streichgesten",
        ["Default"] = "Standard",
        ["Longer"] = "Länger",
        ["Longest"] = "Am längsten",
        ["Optimized Charge Limit"] = "Optimiertes Ladelimit",
        ["Connect to view these settings."] = "Zum Anzeigen dieser Einstellungen verbinden.",
        ["Adjusts the volume of media in response to your environment."] = "Passt die Medienlautstärke an deine Umgebung an.",
        ["Lowers media volume and reduces background noise when you start speaking to other people."] = "Senkt die Medienlautstärke und reduziert Hintergrundgeräusche, sobald du mit anderen sprichst.",
        ["When this is On, AirPods listening modes will include an Off option. Your hearing is not protected when the listening mode is set to Off."] = "Fügt den Hörmodi die Option „Aus“ hinzu. Im Modus „Aus“ ist dein Gehör nicht geschützt.",
        ["Adjust the volume of media and calls by swiping up or down on the Touch control of AirPods Pro."] = "Streiche auf der Touch-Steuerung der AirPods Pro nach oben oder unten, um die Lautstärke für Medien und Anrufe anzupassen.",
        ["AirPods can learn from your daily usage and determine when to charge to an optimized limit and when to allow for full charge. This limit adapts to your daily usage and preserves your battery lifespan over time."] = "AirPods lernen aus deiner täglichen Nutzung und entscheiden, wann sie bis zum optimierten Limit oder vollständig geladen werden. Das schont die Batterie.",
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
        ["Cancel"] = "Abbrechen", ["Settings"] = "Einstellungen", ["General"] = "Allgemein",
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
            if (item.Tag is string key && !key.StartsWith("Device/", StringComparison.Ordinal)) item.Content = T(key);
        Root.FlowDirection = Data.B("rtl") ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
    }
}
