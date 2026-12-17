namespace SlabCam.Models;

/// <summary>
/// Every user-visible English string in one immutable place. Instances are plain data:
/// nothing here observes or notifies, because labels never change at runtime.
/// </summary>
public sealed record Labels
{
    // Window, sections and headers.
    public string AppTitle { get; init; } = "SlabCam";
    public string DeviceAndCamera { get; init; } = "Device & Camera";
    public string LiveControls { get; init; } = "Live Controls";
    public string Instant { get; init; } = "INSTANT";
    public string VideoOutput { get; init; } = "Video Output";
    public string Orientation { get; init; } = "Orientation";
    public string AspectRatio { get; init; } = "Aspect Ratio";
    public string Resolution { get; init; } = "Resolution";
    public string FrameRate { get; init; } = "Frame Rate";
    public string Bitrate { get; init; } = "Bitrate";
    public string Codec { get; init; } = "Codec";
    public string Shortcuts { get; init; } = "Shortcuts";

    // Viewfinder and status pill.
    public string Cropped { get; init; } = "Cropped";
    public string Spinning { get; init; } = "Spinning";
    public string Obamified { get; init; } = "Obamified";
    public string SlabCamViewfinder { get; init; } = "SlabCam Viewfinder";
    public string ConnectingToPhoneCamera { get; init; } = "Connecting to phone camera…";
    public string ConnectPhoneHint { get; init; } =
        "Connect an unlocked Android 12+ phone via USB or wireless ADB, then press Start.";
    public string ConnectPhoneError { get; init; } =
        "Connect an unlocked phone with USB debugging enabled.";

    // Stream controls.
    public string Start { get; init; } = "Start";
    public string Stop { get; init; } = "Stop";
    public string Starting { get; init; } = "Starting…";
    public string Uw { get; init; } = "UW";
    public string Tele { get; init; } = "Tele";
    public string Zoom { get; init; } = "Zoom";
    public string LockCropRatio { get; init; } = "Lock ratio";
    public string LockCropRatioTooltip { get; init; } = "Keep the crop's shape while resizing it";
    public string ResetCrop { get; init; } = "Reset";
    public string ResetCropTooltip { get; init; } = "Reset the crop to the full frame";

    // Device and camera pickers.
    public string NoPhoneDetected { get; init; } = "No phone detected";
    public string Refresh { get; init; } = "Refresh";
    public string PairPhone { get; init; } = "Pair a phone over Wi-Fi…";
    public string PairPhoneTitle { get; init; } = "Pair a phone over Wi-Fi";
    public string PairStepWirelessDebugging { get; init; } =
        "1. On the phone, turn on Wireless debugging in Settings › Developer options. No Developer options? Tap Build number 7 times in Settings › About phone.";
    public string PairStepSameNetwork { get; init; } =
        "2. Keep the phone on the same Wi-Fi network as this PC.";
    public string PairStepScan { get; init; } =
        "3. Tap Wireless debugging › Pair device with QR code, and scan this code:";
    public string PairWithCodeHint { get; init; } =
        "Or tap Pair device with pairing code, and enter what the phone shows:";
    public string PairingAddress { get; init; } = "IP address & port";
    public string PairingCode { get; init; } = "Pairing code";
    public string Pair { get; init; } = "Pair";
    public string Close { get; init; } = "Close";
    public string PairUsbHint { get; init; } =
        "A USB cable works too: plug the phone in and allow USB debugging.";
    public string PairingWaiting { get; init; } = "Waiting for the phone…";
    public string PairingInProgress { get; init; } = "Pairing…";
    public string PairingConnecting { get; init; } = "Paired. Connecting…";
    public string PairingFailed { get; init; } =
        "Couldn't pair: {0}. Try again; the QR code has been renewed.";
    public string PairingNoAnswer { get; init; } = "the phone didn't answer";
    public string PairingNotConnected { get; init; } =
        "Paired, but the phone didn't connect. Check that Wireless debugging is still on, then press Refresh.";
    public string DefaultBack { get; init; } = "Default (Back)";
    public string Back { get; init; } = "Back";
    public string Front { get; init; } = "Front";
    public string External { get; init; } = "External";
    public string Usb { get; init; } = "USB";
    public string WiFi { get; init; } = "Wi-Fi";

    // Live toggles.
    public string Torch { get; init; } = "Torch";
    public string Mirror { get; init; } = "Mirror";
    public string Flip180 { get; init; } = "Flip 180°";
    public string FunEffects { get; init; } = "Fun Effects";

    // Fun effects.
    public string SpinThatShit { get; init; } = "Spin That Shit";
    public string Obamify { get; init; } = "Obamify";
    public string UnObamify { get; init; } = "Un-Obamify";
    public string ObamifyTooltip { get; init; } =
        "Freeze frame and morph pixels into Obama (adapted from Spu7Nix/obamify, MIT)";
    public string ObamifyCredit { get; init; } =
        "Obamify effect adapted from Spu7Nix/obamify (MIT License)";
    public string Obama { get; init; } = "Obama";
    public string ObamaStrength { get; init; } = "Obama strength";
    public string ObamaStrengthTooltip { get; init; } =
        "Lower keeps more of your original frame (applies on next Obamify)";
    public string ChooseTarget { get; init; } = "Choose…";
    public string ComputerVision { get; init; } = "Computer Vision";
    public string HidePreview { get; init; } = "Hide Preview (reduces CPU impact)";
    public string ComputerVisionTooltip { get; init; } =
        "Face and hand tracking effects. Uses extra CPU while one of them is on.";
    public string VisionFailed { get; init; } = "Computer vision couldn't start: {0}";
    public string VisionNeedsVcRuntime { get; init; } =
        "Computer vision needs the Microsoft Visual C++ Redistributable (x64). Install it from aka.ms/vc14/vc_redist.x64.exe, then restart SlabCam.";
    public string DealWithIt { get; init; } = "Deal With It";
    public string DealWithItTooltip { get; init; } = "Drops pixel sunglasses onto your face";
    public string FaceFollow { get; init; } = "Face Follow";
    public string BigHead { get; init; } = "Big Head";
    public string SlapToSpin { get; init; } = "Slap to Spin";
    public string SlapToSpinTooltip { get; init; } =
        "Show a hand, then swipe it fast across the frame to spin";
    public string ShowTracking { get; init; } = "Show Tracking (preview only)";
    public string TakeGlassesOff { get; init; } = "Take Glasses Off";

    // Effect tuning sliders.
    public string ShowTuning { get; init; } = "Tune Effects";
    public string ResetTuning { get; init; } = "Reset";
    public string TuneTracking { get; init; } = "Tracking";
    public string TuneZoom { get; init; } = "Zoom";
    public string TuneHeadroom { get; init; } = "Face height in crop";
    public string TuneGlideTime { get; init; } = "Glide time (s)";
    public string TuneDeadZone { get; init; } = "Dead zone";
    public string TuneZoomOutAfter { get; init; } = "Zoom out after losing face (s)";
    public string TuneStrength { get; init; } = "Head size";
    public string TuneBulgeSize { get; init; } = "Area";
    public string TuneCentreLift { get; init; } = "Centre lift";
    public string TuneSmoothing { get; init; } = "Smoothing (s)";
    public string TuneDropTime { get; init; } = "Drop time (s)";
    public string TuneLiftTime { get; init; } = "Lift time (s)";
    public string TuneGlassesSize { get; init; } = "Glasses size";
    public string TuneGlassesHeight { get; init; } = "Glasses height";
    public string TuneMinTravel { get; init; } = "Swipe distance";
    public string TuneMaxDuration { get; init; } = "Max swipe time";
    public string TuneHorizontalRatio { get; init; } = "Horizontal vs vertical ratio";
    public string TuneMinMotion { get; init; } = "Min moving area";
    public string TuneMaxMotion { get; init; } = "Max moving area";
    public string TunePixelThreshold { get; init; } = "Pixel change threshold";
    public string TuneHandMemory { get; init; } = "Hand memory (s, 0 = no hand needed)";
    public string TuneHeadExclusion { get; init; } = "Ignore motion around head (face sizes)";
    public string TuneCooldown { get; init; } = "Cooldown (s)";
    public string TuneDetectionRate { get; init; } = "Detections / s";
    public string TuneDetectionResolution { get; init; } = "Resolution";
    public string TuneFaceConfidence { get; init; } = "Face confidence";
    public string TuneHandConfidence { get; init; } = "Hand confidence";
    public string ResetTargetTooltip { get; init; } = "Reset target back to Obama";

    // Target crop dialog and file picker.
    public string CropTargetTitle { get; init; } = "Crop Target Image";
    public string CropTargetHint { get; init; } =
        "Drag to move, drag corners or scroll to resize (1:1 square, 128×128).";
    public string Reset { get; init; } = "Reset";
    public string Cancel { get; init; } = "Cancel";
    public string UseTarget { get; init; } = "Use Target";
    public string SelectObamifyTargetImage { get; init; } = "Select Obamify Target Image";
    public string ImageFiles { get; init; } = "Image Files";

    // Orientation and aspect ratio.
    public string Landscape { get; init; } = "Landscape";
    public string Portrait { get; init; } = "Portrait";
    public string Native { get; init; } = "Native";

    // Preset options.
    public string Decoder { get; init; } = "Decoder";
    public string DecoderCuda { get; init; } = "NVIDIA (NVDEC)";
    public string DecoderVaapi { get; init; } = "VA-API";
    public string DecoderD3D11va { get; init; } = "Direct3D 11";
    public string DecoderCpu { get; init; } = "CPU";
    public string Auto { get; init; } = "Auto";
    public string Max { get; init; } = "Max";
    public string PriorityBalanced { get; init; } = "Priority: balanced";
    public string PriorityFrameRate { get; init; } = "Priority: frame rate";
    public string PriorityQuality { get; init; } = "Priority: quality";
    public string PriorityManual { get; init; } = "Priority: manual";

    // Errors.
    public string MissingAdb { get; init; } = "Missing required tool: adb";
    public string MissingFfmpeg { get; init; } = "Missing required tool: ffmpeg";

    // Shortcut descriptions.
    public string StartOrStopWebcam { get; init; } = "Start or stop webcam";
    public string TogglePortraitOrLandscape { get; init; } = "Toggle portrait or landscape";
    public string ToggleHorizontalMirror { get; init; } = "Toggle horizontal mirror";
    public string Toggle180Flip { get; init; } = "Toggle 180° flip";
    public string ToggleCameraTorch { get; init; } = "Toggle camera torch";
    public string ZoomInOrOut { get; init; } = "Zoom in or out";
    public string ResetVisualCrop { get; init; } = "Reset visual crop";
    public string SpinTheCameraViewIn3D { get; init; } = "Spin the camera view in 3D";
    public string FreezeFrameAndMorphIntoObama { get; init; } = "Freeze frame and morph into Obama";
    public string RefreshAdbDevices { get; init; } = "Refresh ADB devices";
    public string ShowOrHideTheShortcuts { get; init; } = "Show or hide the shortcuts";
    public string Quit { get; init; } = "Quit";
}
