; Установщик Roy (Inno Setup 6). Собирается в GitHub Actions: scripts/build-windows.ps1
; Ставит программу в Program Files\Roy, службу Roy (скрытая учётка roy-svc), значок в трее с автозапуском.
; Удаление из «Программ» убирает службу и учётку; полное удаление со всеми следами — roy-tools.ps1 (Обслуживание).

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

[InstallDelete]
; С 0.2.0 окно — веб-страница: убираем файлы прежнего окна (WinUI) из папки программы
Type: filesandordirs; Name: "{app}\app"

[Icons]
Name: "{autoprograms}\Roy"; Filename: "{app}\app\Roy.exe"
; Значок в трее у каждого пользователя после входа
Name: "{commonstartup}\Roy"; Filename: "{app}\app\Roy.exe"; Parameters: "--background"
; Обслуживание: диагностика, обновление, переустановка, полное удаление
Name: "{autoprograms}\Roy — обслуживание"; Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""{app}\agent\roy-tools.ps1"""; IconFilename: "{app}\app\Roy.exe"

[Run]
Filename: "{app}\app\Roy.exe"; Description: "Открыть Roy"; Flags: nowait postinstall runasoriginaluser

[UninstallRun]
Filename: "taskkill.exe"; Parameters: "/IM Roy.exe /F"; Flags: runhidden; RunOnceId: "KillTray"
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\agent\uninstall-service.ps1"" -RemoveServiceAccount"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveService"

[Code]
function InitializeSetup: Boolean;
var
  Code: Integer;
  Tools: String;
begin
  Result := True;
  // Roy уже стоит и установщик запущен вручную: предлагаем переустановку или обслуживание
  if WizardSilent or not RegKeyExists(HKLM, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7E3A1F52-5C1B-4D8E-9A61-2B7F0C4D9E10}_is1') then Exit;
  case TaskDialogMsgBox('Roy уже установлен на этом ПК',
      'Переустановить — поставить эту версию поверх (настройки и ключ сети сохранятся).' + #13#10 +
      'Обслуживание — диагностика, обновление с GitHub или полное удаление.',
      mbConfirmation, MB_YESNOCANCEL, ['Переустановить', 'Обслуживание', 'Отмена'], 0) of
    IDYES: Result := True;
    IDNO:
      begin
        Result := False;
        ExtractTemporaryFile('roy-tools.ps1');
        Tools := ExpandConstant('{%TEMP}\roy-tools.ps1');
        FileCopy(ExpandConstant('{tmp}\roy-tools.ps1'), Tools, False);
        Exec('powershell.exe', '-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File "' + Tools + '"',
          '', SW_HIDE, ewWaitUntilTerminated, Code);
      end;
  else
    Result := False;
  end;
end;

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
