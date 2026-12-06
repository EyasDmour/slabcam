#ifndef MyAppVersion
  #define MyAppVersion "0.1.0"
#endif
#ifndef MyAppDisplayVersion
  #define MyAppDisplayVersion MyAppVersion
#endif

[Setup]
AppId={{7A9E42C1-8D4B-4F32-9C1E-6F2B8A5D1049}
AppName=SlabCam
AppVersion={#MyAppDisplayVersion}
AppVerName=SlabCam {#MyAppDisplayVersion}
VersionInfoVersion={#MyAppVersion}
AppPublisher=Eyas Dmour
AppPublisherURL=https://github.com/EyasDmour/slabcam
AppSupportURL=https://github.com/EyasDmour/slabcam/issues
AppUpdatesURL=https://github.com/EyasDmour/slabcam/releases
DefaultDirName={autopf}\SlabCam
DefaultGroupName=SlabCam
DisableProgramGroupPage=yes
LicenseFile=..\..\LICENSE
; Admin is required once at install time to register SlabCam's Windows 11
; Media Foundation virtual camera COM DLL in HKLM for the Frame Server service.
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
OutputDir=..\..\dist
OutputBaseFilename=SlabCam-Setup-win64
SetupIconFile=..\..\src\SlabCam\Assets\slabcam.ico
UninstallDisplayIcon={app}\slabcam.exe
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\..\dist\slabcam-win64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\SlabCam"; Filename: "{app}\slabcam.exe"; Comment: "Turn your Android phone into a webcam"
Name: "{autoprograms}\Collect SlabCam Logs"; Filename: "{app}\Collect-SlabCam-Logs.cmd"; Comment: "Bundle SlabCam and Windows Frame Server logs to Desktop"
Name: "{autodesktop}\SlabCam"; Filename: "{app}\slabcam.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\slabcam.exe"; Parameters: "--register-vcam"; StatusMsg: "Registering SlabCam Windows 11 Virtual Camera..."; Flags: runhidden waituntilterminated
Filename: "{app}\slabcam.exe"; Description: "Launch SlabCam"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\slabcam.exe"; Parameters: "--unregister-vcam"; RunOnceId: "UnregisterSlabCamVCam"; Flags: runhidden waituntilterminated
