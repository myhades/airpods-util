# AirPods Utility credits

## Project origins

AirPods Utility is derived from [WPods v0.4.5](https://github.com/FPNDev/wpods/tree/06671c10a2beb8c8179cb21a697dad31a618c5e8). Thanks to fpndev (rimjoeh), Ilja Nevolin, Yuri Gentili and the contributors who tested Bluetooth adapters. WPods provided the foundation for the Bluetooth service, device sessions, controls, audio and microphone processing, preferences and installer.

The original GNU GPL version 3 text is in LICENSE at the repository root and LICENSE.txt in the installation directory. THIRD-PARTY-NOTICES.txt and PROVENANCE.txt preserve the upstream notices and build records. They also cover components from older builds. The list below identifies the components used by this preview.

## Distributed components

- [usbip-win2](https://github.com/vadimgrn/usbip-win2) by Vadym Hrynchyshyn provides the signed USB/IP drivers. Its BSD 2-Clause license is in THIRD-PARTY-NOTICES.txt.
- [FFmpeg](https://ffmpeg.org/), [RNNoise](https://github.com/xiph/rnnoise) and [liblc3](https://github.com/google/liblc3) provide audio codecs, conversion and noise suppression. See THIRD-PARTY-NOTICES.txt for license texts. The FFmpeg DLLs may be replaced and the application may be reverse engineered to debug modifications to those libraries.
- [Fraunhofer FDK AAC](https://github.com/mstorsjo/fdk-aac/tree/716f4394641d53f0d79c9ddac3fa93b03a49f278) provides the AAC-ELD encoder. See FDK-AAC-NOTICE.txt. The release workflow packages the unmodified codec source and FFmpeg source alongside the installer.
- [ONNX Runtime](https://github.com/microsoft/onnxruntime), [DPDFNet](https://huggingface.co/Ceva-IP/DPDFNet), [FastEnhancer](https://github.com/aask1357/fastenhancer) and [GTCRN](https://github.com/Xiaobin-Rong/gtcrn) support microphone processing. See THIRD-PARTY-NOTICES.txt and native/fetch-models.ps1 for the license terms and model revisions.
- Microsoft .NET libraries and the Windows App SDK provide the service and WinUI runtime. See THIRD-PARTY-NOTICES.txt, the installed dotnet-THIRD-PARTY-NOTICES.txt and the WindowsAppSDK license and notices.
- [Inno Setup](https://github.com/jrsoftware/issrc) and its translation contributors provide the installer framework and localized setup messages.

## Research and design references

- [LibrePods](https://github.com/librepods-org/librepods) documented AAP controls and sensor data. Thanks to IvanChanPing and DroidThug for their [motion and quaternion analysis](https://github.com/librepods-org/librepods/issues/719).
- [Calvados](https://github.com/kronerm/calvados) informed our study of AirPods firmware, device roles and routing.
- [SoundStage for AirPods](https://github.com/capriqqw/soundstage-for-airpods) informed our approach to head tracking and binaural rendering on Windows.
- [NTPods](https://github.com/arctumn/ntpods) and [Ripthulhu’s fork](https://github.com/Ripthulhu/ntpods) informed our work on Bluetooth audio, AAC-ELD, Game Mode and clock coordination.
- [Continuity](https://github.com/furiousMAC/continuity) and [apple-wireshark](https://github.com/pabloaul/apple-wireshark) helped us interpret nearby advertisements and protocol fields.
- [OpenBubbles](https://github.com/OpenBubbles/openbubbles-app) and [rustpush](https://github.com/OpenBubbles/rustpush) provided background on Apple Identity Services.

AirPods Utility is an independent project. Apple, AirPods and macOS are trademarks of Apple Inc. Apple fonts and artwork remain subject to their own terms.
