#ifndef MyAppVersion
  #define MyAppVersion "0.2.0"
#endif

[Setup]
AppId={{7A9E42C1-8D4B-4F32-9C1E-6F2B8A5D1049}
AppName=SlabCam
AppVersion={#MyAppVersion}
AppVerName=SlabCam {#MyAppVersion}
AppPublisher=Eyas Dmour
AppPublisherURL=https://github.com/EyasDmour/slabcam
AppSupportURL=https://github.com/EyasDmour/slabcam/issues
AppUpdatesURL=https://github.com/EyasDmour/slabcam/releases
DefaultDirName={autopf}\SlabCam
DefaultGroupName=SlabCam
DisableProgramGroupPage=yes
LicenseFile=..\..\LICENSE
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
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
Name: "{autodesktop}\SlabCam"; Filename: "{app}\slabcam.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\slabcam.exe"; Description: "Launch SlabCam"; Flags: nowait postinstall skipifsilent
