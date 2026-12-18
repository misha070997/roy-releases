; Установщик Roy (Inno Setup 6). Собирается в GitHub Actions: scripts/build-windows.ps1
; Ставит программу в Program Files\Roy, службу Roy (скрытая учётка roy-svc), значок в трее с автозапуском.
; Удаление убирает службу и учётку; папки синхронизации и C:\ProgramData\Roy не трогает.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif

[Setup]
AppId={{7E3A1F52-5C1B-4D8E-9A61-2B7F0C4D9E10}
AppName=Roy
AppVersion={#AppVersion}
AppPublisher=Roy
DefaultDirName={autopf}\Roy
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\..\out
OutputBaseFilename=RoySetup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\app\Roy.exe
UninstallDisplayName=Roy
CloseApplications=no

[Languages]
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"

[Files]
Source: "..\..\out\windows\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{autoprograms}\Roy"; Filename: "{app}\app\Roy.exe"
; Значок в трее у каждого пользователя после входа
Name: "{commonstartup}\Roy"; Filename: "{app}\app\Roy.exe"

[Run]
Filename: "{app}\app\Roy.exe"; Description: "Открыть Roy"; Flags: nowait postinstall runasoriginaluser

[UninstallRun]
Filename: "taskkill.exe"; Parameters: "/IM Roy.exe /F"; Flags: runhidden; RunOnceId: "KillTray"
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\agent\uninstall-service.ps1"" -RemoveServiceAccount"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveService"

[Code]
procedure StopRoy;
var
  Code: Integer;
begin
  Exec('taskkill.exe', '/IM Roy.exe /F', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Exec('sc.exe', 'stop Roy', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Sleep(3000);
  Exec('taskkill.exe', '/IM Roy.Agent.exe /F', '', SW_HIDE, ewWaitUntilTerminated, Code);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  // Обновление поверх: файлы службы и окна заняты, пока они работают
  StopRoy;
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
  Log: String;
begin
  if CurStep = ssPostInstall then
  begin
    WizardForm.StatusLabel.Caption := 'Настраиваю службу Roy…';
    Log := ExpandConstant('{commonappdata}\Roy\install.log');
    if not Exec('powershell.exe',
        '-NoProfile -ExecutionPolicy Bypass -File "' + ExpandConstant('{app}\agent\install-service.ps1') +
        '" -InstallDir "' + ExpandConstant('{app}\agent') + '" -LogPath "' + Log + '"',
        '', SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then
      MsgBox('Не удалось настроить службу Roy (код ' + IntToStr(Code) + ').' + #13#10 +
             'Подробности: ' + Log, mbError, MB_OK);
  end;
end;
