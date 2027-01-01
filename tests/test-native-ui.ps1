param([string]$Path = "$PSScriptRoot\..\.build\airpods-utility\native-ui")
$ErrorActionPreference = 'Stop'
$folder = [IO.Directory]::CreateDirectory("$PSScriptRoot\..\.build\captures").FullName
$exe = (Resolve-Path "$Path\AirPodsUtility.exe").Path
foreach ($weight in 'Regular', 'Semibold') {
    $file = "Fonts/SF-Pro-Display-$weight.otf"
    $expected = (Get-FileHash -LiteralPath "$PSScriptRoot/../src/AirPodsUtility.UI/$file").Hash
    if ((Get-FileHash -LiteralPath "$Path/$file").Hash -ne $expected) {
        throw "HUD font differs from source: $file"
    }
}
function Send-Frame($data) {
    $child.StandardInput.WriteLine(($data | ConvertTo-Json -Compress -Depth 15))
}
function Assert-Reply($expected) {
    $read = $child.StandardOutput.ReadLineAsync()
    if (!$read.Wait(15000)) { throw "Timeout waiting for $expected" }
    if (!$read.Result) {
        $null = $child.WaitForExit(3000)
        throw "Unexpected exit $($child.ExitCode) waiting for $expected"
    }
    $reply = $read.Result | ConvertFrom-Json
    if ($expected -eq "clearShortcut") {
        if ($reply.type -ne "setHotkey" -or $reply.name -ne "noise.cycle" -or $null -ne $reply.value) {
            throw "Wrong shortcut cleared: $($read.Result)"
        }
        return
    }
    if ($reply.type -ne $expected) { throw "Expected $expected received $($read.Result)" }
    if ($expected -eq "setOverlayPosition" -and $reply.value -ne "taskbar") { throw $read.Result }
    if ($expected -eq "setOverlay" -and $reply.value -ne $false) { throw $read.Result }
    if ($expected -in "page","ink","takeBack") { return $reply }
    if ($expected -eq "setHotkey" -and ($reply.name -ne "connection:1234567890AB.toggle" -or $reply.value.vk -ne 75 -or $reply.value.mods -ne 3)) {
        throw "Unexpected shortcut: $($read.Result)"
    }
    if ($expected -eq "device") { Write-Output "Verified device navigation, fixed header and viewport, cycle checkbox reuse, battery settings and switch identity" }
    if ($expected -eq "setExtraConnections" -and $reply.value -ne $false) { throw $read.Result }
    if ($expected -eq "layout") {
        if ([Math]::Abs($reply.left) -gt 1 -or [Math]::Abs($reply.width) -gt 1) { throw "Misaligned picker: $($read.Result)" }
        if ($reply.animations -and (!$reply.sliding -or !$reply.fading)) { throw "Missing transition: $($read.Result)" }
        Write-Output "Verified picker and transitions $($read.Result)"
    }
    if ($expected -eq "glass") { Write-Output "Verified seven anchors, 2x GPU material and stationary glass under centre movement" }
    if ($expected -eq "motionComplete") { return $reply }
}
function Save-View($name) {
    $file = Join-Path $folder "$name.png"
    Send-Frame @{type="capture";file=$file}
    Assert-Reply "captured"
    if ($name -ne "hud-out-end" -and (Get-Item $file).Length -lt 1000) { throw "Empty render $file" }
    Write-Output "Rendered $name"
}
$battery = @{left=@{pct=88};right=@{pct=92};case=@{pct=53;charging=$true}}
$device = @{id="1234567890AB";name="Alex’s AirPods Pro";art="pro";conn="connected"
    caps=@("adaptive","listeningMode","heartRate","micSide","earDetection","toneVolume","conversationAwareness",
        "allowOff","oneBudAnc","personalizedVolume","pressSpeed","holdDuration")
    saved=@{earDetection=$true;micSide="automatic";listeningMode="transparency";toneVolume=32};host=@{micMode="standard";duckPercent=40};stemModes=@("transparency","noiseCancellation")}
$state = @{ready=$true;eq=@{enabled=$true;low=35;mid=50;high=65};battery=$battery;listeningMode="adaptive";earDetection=$true;heartRate="off";toneVolume=40;
    allowOff=$true;oneBudAnc=$false;conversationAwareness=$true;personalizedVolume=$true;pressSpeed="default";holdDuration="default";micSide="automatic"}
$en = (Get-Content "$PSScriptRoot/../src/AirPodsUtility.Host/Assets/locales/en-US.json" -Raw | ConvertFrom-Json -AsHashtable).labels
$init = @{type="init";theme="dark";labels=$en;lang="en-US";devices=@($device);attached=$device.id;state=$state;hideTray=$true;overlay=$true
    hotkeys=@{items=@(
        @{action="noise.cycle";vk=78;mods=9},@{action="noise.off"},@{action="noise.transparency"},
        @{action="noise.adaptive"},@{action="noise.noiseCancellation"},@{action="mic.cycle";vk=86;mods=9},
        @{action="connection:1234567890AB.toggle"},@{action="connection:1234567890AB.on"},@{action="connection:1234567890AB.off"})}
    languages=@(@{code="en-US";originalName="English"},@{code="zh-CN";originalName="简体中文"})
    mic="live"}
foreach ($mode in @("main","notification","playback")) {
    $argument = if ($mode -eq "playback") { "notification" } else { $mode }
    $psi = [Diagnostics.ProcessStartInfo]::new($exe,"--$argument --capture")
    $psi.WorkingDirectory = Split-Path $exe
    $psi.CreateNoWindow = $true
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $psi.RedirectStandardOutput = $true
    $psi.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $child = [Diagnostics.Process]::Start($psi)
    try {
        Assert-Reply "ready"
        switch ($mode) {
            "main" {
                Send-Frame $init
                Save-View "headphones"
                Send-Frame @{type="preview";testDevice=$true}
                Assert-Reply "device"
                Send-Frame @{type="preview";testReadings=$true;count=2}
                Assert-Reply "readings"
                Send-Frame @{type="battery";battery=@{left=@{pct=69;charging=$true};right=@{pct=67;charging=$true};case=@{pct=60}}}
                Send-Frame @{type="preview";page="Device";expanded=$false}
                Save-View "headphones-batteries"
                Send-Frame @{type="preview";testReadings=$true;count=2}
                Assert-Reply "readings"
                Send-Frame @{type="preview";section="Audio & Routing"}
                Save-View "audio-batteries"
                Send-Frame @{type="preview";testReadings=$true;count=2}
                Assert-Reply "readings"
                Send-Frame @{type="preview";section="Equalizer"}
                Save-View "equalizer-batteries"
                Send-Frame @{type="battery";battery=@{left=@{pct=16};right=@{pct=76}}}
                Send-Frame @{type="preview";testReadings=$true;count=2}
                Assert-Reply "readings"
                1..2 | ForEach-Object {
                    Send-Frame @{type="preview";goBack=$true}
                    Start-Sleep -Milliseconds 320
                }
                foreach ($difference in 10,11) {
                    Send-Frame @{type="battery";battery=@{left=@{pct=60};right=@{pct=(60+$difference)}}}
                    Send-Frame @{type="preview";testReadings=$true;count=([int]($difference -gt 10)+1)}
                    Assert-Reply "readings"
                }
                Send-Frame @{type="battery";battery=$battery}
                Send-Frame @{type="ear";ear=@{left="inEar";right="out"}}
                Send-Frame @{type="preview";testReadings=$true;count=3}
                Assert-Reply "readings"
                Send-Frame @{type="ear";ear=@{left="inEar";right="inEar"}}
                Send-Frame @{type="preview";testReadings=$true;count=2}
                Assert-Reply "readings"
                foreach ($page in @("Device","Hotkeys","Settings")) {
                    Send-Frame @{type="preview";page=$page;expanded=$true}
                    if ($page -ne "Device") {
                        Send-Frame @{type="preview";checkPage=$true}
                        $before = Assert-Reply "page"
                        if ($before.notice -or $before.timer) { throw "Previous notice leaked onto $page" }
                        Send-Frame @{type="toast";toast="noResponse";device=$device.id}
                        Send-Frame @{type="preview";checkPage=$true}
                        $after = Assert-Reply "page"
                        if ($after.notice -or $after.timer) { throw "Warning displayed on $page" }
                    }
                    Save-View "$page-details"
                    if ($page -eq "Device") {
                        Send-Frame @{type="toast";toast="noResponse";device=$device.id}
                        Send-Frame @{type="preview";checkPage=$true}
                        $shown = Assert-Reply "page"
                        if (!$shown.notice -or !$shown.timer -or $shown.message -ne $en["toast.noResponse"]) {
                            throw "Missing or incorrect Headphones warning"
                        }
                        Send-Frame @{type="toast";toast="serviceDown";code="B1"}
                        Send-Frame @{type="preview";checkPage=$true}
                        $service = Assert-Reply "page"
                        if ($service.message -ne $en["toast.serviceDown"]) { throw "Unexpected service warning" }
                        Save-View "headphones-warning"
                    }
                    if ($page -eq "Hotkeys") {
                        Send-Frame @{type="preview";showBottom=$true}
                        Save-View "hotkeys-device"
                        Send-Frame @{type="preview";clearShortcut=$true}
                        Assert-Reply "clearShortcut"
                        Send-Frame @{type="preview";focusShortcut=$true}
                        Assert-Reply "recordHotkey"
                        Send-Frame @{type="preview";bindShortcut=$true}
                        Assert-Reply "setHotkey"
                        Assert-Reply "recordHotkey"
                    }
                    if ($page -eq "Settings") {
                        Save-View "settings-overlay"
                        Send-Frame @{type="preview";testOverlay=$true}
                        Assert-Reply "setExtraConnections"
                        Assert-Reply "setOverlayPosition"
                        Assert-Reply "setOverlay"
                        Assert-Reply "previewOverlay"
                        Send-Frame @{type="preview";testLanguage=$true;index=2}
                        Assert-Reply "setLanguage"
                        Send-Frame @{type="languageSaved";code="zh-CN";restart=$true}
                        Start-Sleep -Milliseconds 500
                        Send-Frame @{type="preview";cancelQuit=$true}
                        Assert-Reply "cancelled"
                        Start-Sleep -Milliseconds 320
                        Send-Frame @{type="preview";testLanguage=$true;index=0}
                        Assert-Reply "setLanguage"
                        Send-Frame @{type="languageSaved";code="";restart=$false}
                        Send-Frame @{type="preview";testLanguage=$true;index=2}
                        Assert-Reply "setLanguage"
                        Send-Frame @{type="languageSaved";code="zh-CN";restart=$true}
                        Start-Sleep -Milliseconds 500
                        Send-Frame @{type="preview";confirmQuit=$true}
                        Assert-Reply "restartApplication"
                        Start-Sleep -Milliseconds 320
                        Send-Frame @{type="preview";testLayout=$true}
                        Assert-Reply "layout"
                    }
                }
                foreach ($page in "Settings", "Hotkeys", "Device") {
                    Send-Frame @{type="preview";goBack=$true}
                    Start-Sleep -Milliseconds 320
                    Send-Frame @{type="preview";checkPage=$true}
                    $stateReply = Assert-Reply "page"
                    if ($stateReply.expanded) { throw "Stale expansion on return to $page" }
                    if ($stateReply.notice -or $stateReply.timer) { throw "Stale warning on back navigation" }
                    if ($stateReply.page -ne $page -or $stateReply.back -ne ($page -ne "Device")) {
                        throw "Back navigation failed for $page"
                    }
                }
                Write-Output "Verified title bar history and inline shortcut removal"
                Send-Frame @{type="preview";page="Device";paneOpen=$false}
                Save-View "headphones-compact"
                Send-Frame @{type="preview";page="Settings";paneOpen=$true}
                $labels = (Get-Content "$PSScriptRoot/../src/AirPodsUtility.Host/Assets/locales/zh-CN.json" -Raw | ConvertFrom-Json -AsHashtable).labels
                Send-Frame @{type="labels";lang="zh-CN";labels=$labels}
                Save-View "settings-zh"
                Send-Frame @{type="preview";testQuit=$true}
                Start-Sleep -Milliseconds 450
                Send-Frame @{type="preview";cancelQuit=$true}
                Assert-Reply "cancelled"
                Start-Sleep -Milliseconds 300
                Send-Frame @{type="labels";lang="en-US";labels=$en}
                Send-Frame @{type="preview";page="Device";width=680}
                Send-Frame @{type="battery";battery=$battery}
                Save-View "headphones-batteries-narrow"
                Send-Frame @{type="preview";testReadings=$true;count=2}
                Assert-Reply "readings"
                Send-Frame @{type="battery";battery=@{}}
                Send-Frame @{type="preview";testReadings=$true;count=0}
                Assert-Reply "readings"
                $device.batteries = $battery
                $device.conn = "notConnected"
                Send-Frame @{type="devices";devices=@($device);attached=$null}
                Send-Frame @{type="state";state=$null}
                Send-Frame @{type="preview";page="Device";expanded=$true}
                Save-View "not-connected"
                Send-Frame @{type="preview";testOffline=$true}
                Assert-Reply "offline"
                Send-Frame @{type="preview";showBottom=$true}
                Save-View "offline-settings"
                $device.conn = "elsewhere"
                $device.name = "Alex’s AirPods Pro with a long device name"
                Send-Frame @{type="devices";devices=@($device);attached=$null}
                Send-Frame @{type="preview";width=680;page="Device"}
                Save-View "headphones-narrow"
                Send-Frame @{type="preview";page="Settings";expanded=$true}
                Save-View "settings-narrow"
                Send-Frame @{type="preview";testQuit=$true}
                Start-Sleep -Milliseconds 450
                Send-Frame @{type="preview";confirmQuit=$true}
                Assert-Reply "quit"
                Write-Output "Verified shortcut entry, quit cancellation and confirmation"
            }
            "notification" {
                Send-Frame @{type="status";kind="connected";detail="Connected";name=$device.name;battery=$battery;theme="light"}
                Save-View "connected"
                Send-Frame @{type="status";kind="connected";detail="Connected";name="Lee’s APP 3";battery=@{left=@{pct=80};right=@{pct=80}};theme="light"}
                Save-View "hud-reference"
                Send-Frame @{type="previewMotion";ms=100;exit=$false}
                Save-View "hud-in-100"
                Send-Frame @{type="previewMotion";ms=217;exit=$false}
                Save-View "hud-in-217"
                Send-Frame @{type="previewMotion";ms=100;exit=$true}
                Save-View "hud-out-100"
                Send-Frame @{type="previewMotion";ms=550;exit=$true}
                Save-View "hud-out-end"
                Send-Frame @{type="status";kind="connected";detail="Connected";name="AirPods Pro 3";state=@{};theme="dark"}
                Save-View "hud-await-battery"
                Send-Frame @{type="battery";battery=@{right=@{pct=100};case=@{pct=11}}}
                Save-View "hud-updated"
                Send-Frame @{type="status";kind="listening";name="AirPods Pro";detail="Transparency";theme="dark";battery=$battery}
                Save-View "hud-listening"
                Send-Frame @{type="status";kind="lowBattery";name="AirPods Pro";detail="Low Battery";theme="light";pct=8}
                Save-View "hud-low"
                Send-Frame @{type="status";kind="lowBattery";caseBattery=$true;art="AirPods Pro 3";name="Alex’s AirPods Pro";detail="充电盒电量不足";language="zh-CN";theme="dark";pct=10;battery=@{left=@{pct=82}}}
                Save-View "hud-case-zh"
                Send-Frame @{type="status";kind="lowBattery";caseBattery=$true;art="AirPods Pro 3";name="Alex’s AirPods Pro";detail="Case Low Battery";language="en-US";theme="light";pct=5}
                Save-View "hud-case-en"
                Send-Frame @{type="status";kind="listening";name="Alex’s AirPods Pro";detail="Noise Cancellation";theme="dark";battery=@{left=@{pct=14}}}
                Save-View "hud-dark14"
                Send-Frame @{type="status";kind="listening";name="小明的 AirPods Pro";detail="通透模式";theme="light";battery=@{left=@{pct=14}}}
                Save-View "hud-zh"
                Send-Frame @{type="status";kind="listening";name="Alex’s AirPods Pro";detail="降噪";language="zh-CN";theme="dark";battery=@{left=@{pct=9}}}
                Save-View "hud-zh-anc"
                Send-Frame @{type="status";kind="listening";name="Alex’s AirPods Pro";detail="Transparenz";language="de-DE";theme="light";battery=@{left=@{pct=9}}}
                Save-View "hud-de-transparency"
                Send-Frame @{type="status";kind="moved";name="Alex’s AirPods Pro";detail="已经移到iPhone";language="zh-CN";theme="dark"}
                Save-View "hud-zh-moved"
                Send-Frame @{type="status";kind="connectionFailed";name="AirPods";detail="Verbindung fehlgeschlagen";theme="light";battery=$battery}
                Save-View "hud-de"
                Send-Frame @{type="status";kind="disconnected";name="AirPods Pro";detail="Disconnected";theme="dark";battery=$battery}
                Save-View "hud-disconnected"
                Send-Frame @{type="status";kind="connecting";name="AirPods Pro";detail="Connecting…";theme="dark";battery=$battery}
                Save-View "hud-connecting"
                Send-Frame @{type="testGlass"}
                Assert-Reply "glass"
            }
            "playback" {
                Send-Frame @{type="status";kind="connecting";id="pending";detail="Connecting…";name="AirPods";play=$true}
                Start-Sleep -Milliseconds 6500
                Send-Frame @{type="endConnecting";id="unrelated"}
                Start-Sleep -Milliseconds 2200
                Send-Frame @{type="testInk"}
                if ((Assert-Reply "ink").detail -ne "Connecting") { throw "Early Connecting dismissal" }
                Send-Frame @{type="endConnecting";id="pending";failure="Connection Failed"}
                Start-Sleep -Milliseconds 160
                Send-Frame @{type="testInk"}
                $failed = Assert-Reply "ink"
                if ($failed.detail -ne "Connection Failed" -or $failed.active -ne "Detail") { throw "Pending replacement: $failed" }
                $failedMotion = Assert-Reply "motionComplete"
                if ($failedMotion.elapsed -lt 3530 -or $failedMotion.elapsed -gt 3900) { throw "Failure duration: $failedMotion" }
                Send-Frame @{type="status";kind="connecting";id="pending";detail="Connecting";name="AirPods";play=$true}
                Start-Sleep -Milliseconds 900
                $cancel = [Diagnostics.Stopwatch]::StartNew()
                Send-Frame @{type="endConnecting";id="pending"}
                $done = Assert-Reply "motionComplete"
                if ($cancel.ElapsedMilliseconds -lt 520 -or $cancel.ElapsedMilliseconds -gt 1200 -or $done.exit -lt 2) { throw "Invalid Connecting exit: $done" }
                Write-Output "Verified pending, failure lifetime and cancellation"
                $hover = @{type="status";kind="listening";id="pair";detail="Adaptive";name="AirPods";play=$true}
                Send-Frame $hover
                Start-Sleep -Milliseconds 900
                Send-Frame @{type="testHover";hover=$true}
                Start-Sleep -Milliseconds 4100
                $leave = [Diagnostics.Stopwatch]::StartNew()
                Send-Frame @{type="testHover";hover=$false}
                $held = Assert-Reply "motionComplete"
                if ($leave.ElapsedMilliseconds -lt 2500 -or $leave.ElapsedMilliseconds -gt 2950) { throw "Hover floor: $held" }
                Send-Frame $hover
                Start-Sleep -Milliseconds 750
                Send-Frame @{type="testHover";hover=$true}
                Start-Sleep -Milliseconds 750
                Send-Frame @{type="testHover";hover=$false}
                $early = Assert-Reply "motionComplete"
                if ($early.elapsed -lt 4530 -or $early.elapsed -gt 4900) { throw "Early hover: $early" }
                Send-Frame $hover
                Start-Sleep -Milliseconds 900
                Send-Frame @{type="testHover";hover=$true}
                Start-Sleep -Milliseconds 500
                $close = [Diagnostics.Stopwatch]::StartNew()
                Send-Frame @{type="testClose"}
                $closed = Assert-Reply "motionComplete"
                if ($close.ElapsedMilliseconds -lt 520 -or $close.ElapsedMilliseconds -gt 1200 -or $closed.exit -lt 2) { throw "Close: $closed" }
                Write-Output "Verified early and extended hover, two-second floor and close exit"
                Send-Frame @{type="status";kind="connected";detail="Connected";name="AirPods";battery=$battery;theme="light";play=$true}
                $motion = Assert-Reply "motionComplete"
                if ($motion.elapsed -lt 8870 -or $motion.elapsed -gt 9400 -or $motion.entry -lt 2 -or $motion.exit -lt 2) {
                    throw "Unexpected HUD playback $motion"
                }
                Write-Output "HUD playback $motion"
                # A late battery message cannot revive the old layer. A new status
                # must render in the same process, even at a different anchor.
                Send-Frame @{type="battery";battery=$battery}
                Send-Frame @{type="status";kind="listening";name="AirPods";detail="Transparency";position="bottomRight";theme="dark";play=$true}
                Save-View "hud-reused"
                $short = Assert-Reply "motionComplete"
                if ($short.elapsed -lt 4530 -or $short.elapsed -gt 5000 -or $short.entry -lt 2 -or $short.exit -lt 2) {
                    throw "Unexpected listening mode playback $short"
                }
                Write-Output "Listening mode playback $short"

                $notice = @{type="status";kind="listening";name="AirPods";id="pair";detail="Adaptive";battery=$battery;play=$true}
                Send-Frame $notice
                Start-Sleep -Milliseconds 250
                $notice.detail = "Transparency"
                Send-Frame $notice
                Start-Sleep -Milliseconds 160
                Send-Frame @{type="testInk"}
                $ink = Assert-Reply "ink"
                if ($ink.active -ne "None" -or $ink.detail -ne "Transparency") { throw "Replacement during entry: $ink" }
                Start-Sleep -Milliseconds 720
                $notice.detail = "Adaptive"
                Send-Frame $notice
                Start-Sleep -Milliseconds 140
                Send-Frame @{type="testInk"}
                $ink = Assert-Reply "ink"
                if ($ink.active -ne "Detail") { throw "Only the subtitle should change: $ink" }
                Send-Frame @{type="battery";id="pair";battery=@{left=@{pct=52}}}
                Start-Sleep -Milliseconds 140
                Send-Frame @{type="testInk"}
                $ink = Assert-Reply "ink"
                if ($ink.active -ne "Detail, Accessory") { throw "Overlapping updates: $ink" }
                Start-Sleep -Milliseconds 700
                Send-Frame @{type="status";kind="moved";name="AirPods";id="pair";detail="Moved to Mac";play=$true}
                Start-Sleep -Milliseconds 800
                $click = [Diagnostics.Stopwatch]::StartNew()
                Send-Frame @{type="testArrow"}
                Send-Frame @{type="testArrow"}
                if ((Assert-Reply "takeBack").id -ne "pair") { throw "Unexpected switch-back target" }
                Send-Frame @{type="status";kind="connected";name="AirPods";detail="Connected";play=$true}
                $exit = Assert-Reply "motionComplete"
                if ($exit.exit -lt 2 -or $click.ElapsedMilliseconds -lt 520 -or $click.ElapsedMilliseconds -gt 1200) {
                    throw "Arrow should dismiss via the regular exit: $exit"
                }
                Start-Sleep -Milliseconds 220
                Send-Frame @{type="testInk"}
                $ink = Assert-Reply "ink"
                if ($ink.active -ne "None" -or $ink.detail -ne "Connected") { throw "Queued confirmation: $ink" }
                Write-Output "Verified per-element transitions, click dismissal and queued handoff confirmation"
            }
        }
        $child.StandardInput.Close()
        if (!$child.WaitForExit(5000) -or $child.ExitCode -ne 0) { throw "Child did not exit cleanly" }
    } finally {
        if (!$child.HasExited) { $child.Kill() }
        $child.Dispose()
    }
}
