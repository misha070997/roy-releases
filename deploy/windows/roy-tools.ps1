<#
  Roy: диагностика, обновление, переустановка и полное удаление.
  Запускается из установщика (RoySetup.exe на ПК, где Roy уже стоит), из окна Roy (вкладка «Управление»)
  и из меню «Пуск» → «Roy — обслуживание».
    -Action Menu       окно с кнопками (по умолчанию)
    -Action Diagnose   отчёт на рабочий стол
    -Action Update     скачать новую версию, если она есть, и поставить
    -Action Reinstall  скачать актуальную версию и поставить заново
    -Action Remove     удалить Roy со всеми следами (с двумя подтверждениями)
  Папки, которые синхронизировались, НЕ удаляются никогда.
#>
param(
    [ValidateSet('Menu', 'Diagnose', 'Update', 'Reinstall', 'Remove')]
    [string]$Action = 'Menu'
)
$ErrorActionPreference = 'Continue'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing

$Repo = 'misha070997/roy-releases'
$InstallDir = Join-Path $env:ProgramFiles 'Roy'
$DataDir = Join-Path $env:ProgramData 'Roy'

function Test-Admin {
    ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
}

# Всё, кроме диагностики, требует прав администратора: перезапускаемся с запросом UAC
if ($Action -in 'Update', 'Reinstall', 'Remove' -and -not (Test-Admin)) {
    Start-Process powershell.exe -Verb RunAs -ArgumentList @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Action', $Action)
    exit
}

function Show-Msg($text, $icon = 'Information', $buttons = 'OK') {
    [System.Windows.Forms.MessageBox]::Show($text, 'Roy', $buttons, $icon)
}

function Get-InstalledVersion {
    $f = Join-Path $InstallDir 'version.txt'
    if (Test-Path $f) { return (Get-Content $f -Raw).Trim() }
    return $null
}

function Get-LatestRelease {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $r = Invoke-RestMethod "https://api.github.com/repos/$Repo/releases/latest" -Headers @{ 'User-Agent' = 'Roy' } -TimeoutSec 20
    $asset = $r.assets | Where-Object name -eq 'RoySetup.exe' | Select-Object -First 1
    if (-not $asset) { throw 'В последней версии нет RoySetup.exe' }
    [pscustomobject]@{ Version = $r.tag_name.TrimStart('v'); Url = $asset.browser_download_url }
}

function Invoke-Diagnose {
    $sb = [Text.StringBuilder]::new()
    function Add($s) { [void]$sb.AppendLine($s) }
    Add "Диагностика Roy — $(Get-Date -Format 'dd.MM.yyyy HH:mm')  ПК: $env:COMPUTERNAME"
    Add ''
    Add "Установленная версия: $(Get-InstalledVersion)"
    try { $l = Get-LatestRelease; Add "Последняя на GitHub:  $($l.Version)" } catch { Add "Последняя на GitHub:  не удалось узнать ($($_.Exception.Message))" }
    Add "Папка программы: $InstallDir  (есть: $(Test-Path $InstallDir))"
    foreach ($f in 'app\Roy.exe', 'app\Roy.pri', 'agent\Roy.Agent.exe') {
        Add "  $f : $(if (Test-Path (Join-Path $InstallDir $f)) { 'есть' } else { 'НЕТ' })"
    }
    Add ''
    $svc = Get-Service Roy -ErrorAction SilentlyContinue
    Add "Служба Roy: $(if ($svc) { "$($svc.Status), запуск $($svc.StartType)" } else { 'НЕ УСТАНОВЛЕНА' })"
    Add "Учётка roy-svc: $(if (Get-LocalUser roy-svc -ErrorAction SilentlyContinue) { 'есть' } else { 'нет' })"
    $port = 47800
    try {
        $cfg = Get-Content (Join-Path $DataDir 'config.json') -Raw -ErrorAction Stop | ConvertFrom-Json
        if ($cfg.port) { $port = $cfg.port }
    } catch { }
    try {
        $s = Invoke-RestMethod "http://127.0.0.1:$port/api/status" -TimeoutSec 5
        Add "Агент отвечает на порту ${port}: да (узел $($s.nodeName))"
    } catch { Add "Агент отвечает на порту ${port}: НЕТ ($($_.Exception.Message))" }
    Add "Окно Roy.exe запущено: $(if (Get-Process Roy -ErrorAction SilentlyContinue) { 'да' } else { 'нет' })"
    foreach ($n in 'Roy Agent', 'Roy Discovery') {
        $r = Get-NetFirewallRule -DisplayName $n -ErrorAction SilentlyContinue
        Add "Брандмауэр «$n»: $(if ($r) { "есть ($($r.Profile))" } else { 'нет' })"
    }
    $ts = Get-Command tailscale -ErrorAction SilentlyContinue
    Add "Tailscale: $(if ($ts) { (& tailscale ip -4 2>$null) -join ' ' } else { 'не установлен' })"
    $sshd = Get-Service sshd -ErrorAction SilentlyContinue
    Add "OpenSSH Server: $(if ($sshd) { $sshd.Status } else { 'не установлен' })"
    Add ''
    Add 'Сбои Roy за сутки (журнал Windows):'
    $ev = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Id = 1000, 1026; StartTime = (Get-Date).AddDays(-1) } -ErrorAction SilentlyContinue |
        Where-Object { $_.Message -match 'Roy' } | Select-Object -First 5
    if ($ev) { $ev | ForEach-Object { Add "  $($_.TimeCreated): $(($_.Message -split "`n")[0..2] -join ' | ')" } } else { Add '  нет' }
    $log = Join-Path $DataDir 'install.log'
    if (Test-Path $log) { Add ''; Add 'Конец журнала установки:'; Get-Content $log -Tail 15 | ForEach-Object { Add "  $_" } }
    $agentLog = Get-ChildItem (Join-Path $DataDir 'logs') -Filter *.log -ErrorAction SilentlyContinue | Sort-Object LastWriteTime | Select-Object -Last 1
    if ($agentLog) { Add ''; Add "Конец журнала агента ($($agentLog.Name)):"; Get-Content $agentLog.FullName -Tail 20 | ForEach-Object { Add "  $_" } }

    $out = Join-Path ([Environment]::GetFolderPath('Desktop')) 'Roy-диагностика.txt'
    $sb.ToString() | Set-Content $out -Encoding UTF8
    Start-Process notepad.exe $out
}

function Invoke-Install([bool]$OnlyIfNewer) {
    try { $l = Get-LatestRelease } catch { Show-Msg "Не удалось связаться с GitHub: $($_.Exception.Message)" 'Error'; return }
    $cur = Get-InstalledVersion
    if ($OnlyIfNewer -and $cur -and ([version]$l.Version -le [version]$cur)) {
        Show-Msg "Установлена последняя версия ($cur). Обновлять нечего."; return
    }
    $tmp = Join-Path $env:TEMP "RoySetup-$($l.Version).exe"
    try { Invoke-WebRequest $l.Url -OutFile $tmp -UseBasicParsing -TimeoutSec 600 }
    catch { Show-Msg "Не удалось скачать: $($_.Exception.Message)" 'Error'; return }
    # Установщик сам останавливает службу и окно, ставит поверх и настраивает службу заново
    $p = Start-Process $tmp -ArgumentList '/SILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -Wait -PassThru
    Remove-Item $tmp -ErrorAction SilentlyContinue
    if ($p.ExitCode -eq 0) { Show-Msg "Roy $($l.Version) установлен." }
    else { Show-Msg "Установка завершилась с кодом $($p.ExitCode). Запустите диагностику." 'Error' }
}

function Invoke-Remove {
    $a = Show-Msg ("ВНИМАНИЕ: Roy будет удалён с этого ПК полностью:`n`n" +
        "• служба Roy и скрытая учётка roy-svc`n• программа в $InstallDir`n" +
        "• настройки и КЛЮЧ СЕТИ в $DataDir (история версий тоже)`n" +
        "• правила брандмауэра, автозапуск, ключи SSH от Roy`n`n" +
        "Ваши папки с файлами НЕ удаляются.`n`nПродолжить?") 'Warning' 'YesNo'
    if ($a -ne 'Yes') { return }
    $b = Show-Msg ("Последнее подтверждение.`n`nКлюч сети и настройки будут удалены без возможности восстановления. " +
        "Чтобы вернуть ПК в сеть, понадобится код приглашения с другого устройства.`n`nУдалить Roy?") 'Stop' 'YesNo'
    if ($b -ne 'Yes') { return }

    Get-Process Roy, Roy.Agent -ErrorAction SilentlyContinue | Stop-Process -Force
    if (Get-Service Roy -ErrorAction SilentlyContinue) {
        Stop-Service Roy -Force -ErrorAction SilentlyContinue
        sc.exe delete Roy | Out-Null
    }
    Get-Process Roy.Agent -ErrorAction SilentlyContinue | Stop-Process -Force
    if (Get-LocalUser roy-svc -ErrorAction SilentlyContinue) {
        Remove-LocalUser roy-svc
        Get-CimInstance Win32_UserProfile | Where-Object { $_.LocalPath -like '*\roy-svc*' } | Remove-CimInstance -ErrorAction SilentlyContinue
    }
    Get-NetFirewallRule -DisplayName 'Roy Agent', 'Roy Discovery' -ErrorAction SilentlyContinue | Remove-NetFirewallRule

    # Ключ Roy в списках SSH (сам OpenSSH не трогаем)
    $ak = @((Join-Path $env:ProgramData 'ssh\administrators_authorized_keys'))
    Get-ChildItem 'C:\Users' -Directory -ErrorAction SilentlyContinue | ForEach-Object { $ak += Join-Path $_.FullName '.ssh\authorized_keys' }
    foreach ($f in $ak) {
        if (Test-Path $f) {
            $lines = Get-Content $f | Where-Object { $_ -notmatch ' roy-network$' }
            Set-Content $f $lines -Encoding ascii
        }
    }
    Get-ChildItem 'C:\Users\*\.ssh\roy_network*' -ErrorAction SilentlyContinue | Remove-Item -Force

    # Деинсталлятор Inno Setup убирает ярлыки и запись в «Программах»
    $unins = Get-ChildItem $InstallDir -Filter 'unins*.exe' -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($unins) { Start-Process $unins.FullName -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -Wait }
    Remove-Item (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\StartUp\Roy.lnk'),
                (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Roy*.lnk') -Force -ErrorAction SilentlyContinue
    Remove-Item $DataDir -Recurse -Force -ErrorAction SilentlyContinue
    Get-ChildItem 'C:\Users\*\AppData\Local\Roy' -Directory -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue

    # Сам этот скрипт лежит в папке программы — её удаляем после выхода
    Start-Process cmd.exe -WindowStyle Hidden -ArgumentList "/c timeout /t 3 >nul & rmdir /s /q `"$InstallDir`""
    Show-Msg 'Roy удалён. Ваши папки с файлами остались на месте.'
}

function Show-Menu {
    $f = New-Object Windows.Forms.Form -Property @{
        Text = 'Roy — обслуживание'; Width = 420; Height = 330; StartPosition = 'CenterScreen'
        FormBorderStyle = 'FixedDialog'; MaximizeBox = $false; Font = New-Object Drawing.Font('Segoe UI', 10)
    }
    $lbl = New-Object Windows.Forms.Label -Property @{
        Text = "Установлена версия: $(if ($v = Get-InstalledVersion) { $v } else { 'нет' })"; Left = 20; Top = 15; Width = 370
    }
    $f.Controls.Add($lbl)
    $y = 50
    foreach ($b in @(
            @('Диагностика', 'Diagnose'), @('Обновить (если есть новая версия)', 'Update'),
            @('Переустановить актуальную версию', 'Reinstall'), @('Удалить Roy полностью', 'Remove'))) {
        $btn = New-Object Windows.Forms.Button -Property @{ Text = $b[0]; Left = 20; Top = $y; Width = 365; Height = 40; Tag = $b[1] }
        $btn.Add_Click({
            $act = $this.Tag
            $f.Hide()
            Start-Process powershell.exe -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-WindowStyle', 'Hidden',
                '-File', "`"$PSCommandPath`"", '-Action', $act)
            $f.Close()
        })
        $f.Controls.Add($btn)
        $y += 50
    }
    $note = New-Object Windows.Forms.Label -Property @{ Text = 'Папки с вашими файлами не удаляются никогда.'; Left = 20; Top = $y + 5; Width = 370; ForeColor = 'Gray' }
    $f.Controls.Add($note)
    [void]$f.ShowDialog()
}

switch ($Action) {
    'Menu' { Show-Menu }
    'Diagnose' { Invoke-Diagnose }
    'Update' { Invoke-Install $true }
    'Reinstall' { Invoke-Install $false }
    'Remove' { Invoke-Remove }
}
