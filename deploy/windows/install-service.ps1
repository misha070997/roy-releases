#requires -RunAsAdministrator
<#
  Установка агента Roy службой Windows.
  Запускать из папки, где лежит Roy.Agent.exe.

  -AccountMode ServiceAccount  (по умолчанию) — создаёт скрытую учётку roy-svc
                               со случайным паролем, служба работает под ней.
  -AccountMode Mapping         — служба работает как LocalSystem, учётки не создаются.
  -Folders                     — папки, на которые выдать права служебной учётке.
#>
param(
    [ValidateSet('ServiceAccount', 'Mapping')]
    [string]$AccountMode = 'ServiceAccount',
    [string[]]$Folders = @(),
    [string]$InstallDir = "$env:ProgramFiles\Roy",
    [string]$LogPath = ''   # установщик RoySetup.exe пишет сюда ход установки
)

$ErrorActionPreference = 'Stop'
$ServiceName = 'Roy'
$SvcUser = 'roy-svc'
$DataDir = Join-Path $env:ProgramData 'Roy'

New-Item -ItemType Directory -Force $InstallDir, $DataDir | Out-Null
if ($LogPath) { Start-Transcript -Path $LogPath -Force | Out-Null }
trap { if ($LogPath) { Stop-Transcript | Out-Null }; break }

# 1. Остановить старую службу, если есть (иначе exe занят)
if (Get-Service $ServiceName -ErrorAction SilentlyContinue) {
    Stop-Service $ServiceName -Force -ErrorAction SilentlyContinue
    sc.exe delete $ServiceName | Out-Null
    Start-Sleep 2
}

# 2. Файлы (установщик уже положил exe в InstallDir — тогда копировать не нужно)
$exe = Join-Path $InstallDir 'Roy.Agent.exe'
$src = Join-Path $PSScriptRoot 'Roy.Agent.exe'
if ([IO.Path]::GetFullPath($src) -ne [IO.Path]::GetFullPath($exe)) { Copy-Item $src $InstallDir -Force }

function Add-UserRight([string]$Sid, [string]$Right) {
    $tmp = Join-Path $env:TEMP "roy-secpol-$([guid]::NewGuid()).inf"
    $db = Join-Path $env:TEMP "roy-secpol-$([guid]::NewGuid()).sdb"
    secedit /export /cfg $tmp /areas USER_RIGHTS | Out-Null
    $lines = Get-Content $tmp
    $line = $lines | Where-Object { $_ -like "$Right *" }
    if ($line) {
        if ($line -notlike "*$Sid*") { $lines = $lines -replace [regex]::Escape($line), "$line,*$Sid" }
    } else {
        $lines = $lines -replace '^\[Privilege Rights\]$', "[Privilege Rights]`r`n$Right = *$Sid"
    }
    $lines | Set-Content $tmp -Encoding Unicode
    secedit /configure /db $db /cfg $tmp /areas USER_RIGHTS | Out-Null
    Remove-Item $tmp, $db -Force -ErrorAction SilentlyContinue
}

if ($AccountMode -eq 'ServiceAccount') {
    # 3a. Скрытая учётка со случайным паролем (его никто не знает и не вводит)
    $bytes = New-Object byte[] 48
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $plain = [Convert]::ToBase64String($bytes) + 'aA1!'
    $pass = ConvertTo-SecureString $plain -AsPlainText -Force

    if (Get-LocalUser $SvcUser -ErrorAction SilentlyContinue) {
        Set-LocalUser $SvcUser -Password $pass -PasswordNeverExpires $true
    } else {
        New-LocalUser $SvcUser -Password $pass -PasswordNeverExpires -UserMayNotChangePassword `
            -Description 'Roy service account' | Out-Null
    }

    # Скрыть с экрана входа
    $hide = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon\SpecialAccounts\UserList'
    New-Item $hide -Force | Out-Null
    New-ItemProperty $hide -Name $SvcUser -Value 0 -PropertyType DWord -Force | Out-Null

    # Права: вход как служба; запрет входа на ПК и по RDP
    $sid = (Get-LocalUser $SvcUser).SID.Value
    Add-UserRight $sid 'SeServiceLogonRight'
    Add-UserRight $sid 'SeDenyInteractiveLogonRight'
    Add-UserRight $sid 'SeDenyRemoteInteractiveLogonRight'

    # Доступ к данным службы и папкам синхронизации
    icacls $DataDir /grant "${SvcUser}:(OI)(CI)M" /T | Out-Null
    foreach ($f in $Folders) {
        $p = [Environment]::ExpandEnvironmentVariables($f)
        if (Test-Path $p) { icacls $p /grant "${SvcUser}:(OI)(CI)M" /T | Out-Null; Write-Host "Права выданы: $p" }
        else { Write-Warning "Папка не найдена: $p" }
    }

    New-Service -Name $ServiceName -BinaryPathName "`"$exe`"" -DisplayName 'Roy' `
        -Description 'Синхронизация файлов между узлами' -StartupType Automatic `
        -Credential (New-Object PSCredential ".\$SvcUser", $pass) | Out-Null
    $plain = $null
}
else {
    # 3b. LocalSystem, учётки не создаются (сопоставление настраивается в config.json → accountMap)
    New-Service -Name $ServiceName -BinaryPathName "`"$exe`"" -DisplayName 'Roy' `
        -Description 'Синхронизация файлов между узлами' -StartupType Automatic | Out-Null
}

# 4. Конфиг содержит ключ сети: доступ только SYSTEM, администраторам и служебной учётке
icacls $DataDir /inheritance:r /grant:r 'SYSTEM:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null
if ($AccountMode -eq 'ServiceAccount') { icacls $DataDir /grant "${SvcUser}:(OI)(CI)M" | Out-Null }

# 5. Перезапуск при сбое
sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/5000/restart/30000 | Out-Null
# Этап 7: перезапуск и при выходе с кодом ошибки (так агент применяет общие настройки и обновления)
sc.exe failureflag $ServiceName 1 | Out-Null
# Агент сам подменяет свой exe при обновлении (подпись пакета проверяется ключом администратора)
if ($AccountMode -eq 'ServiceAccount') { icacls $InstallDir /grant "${SvcUser}:(OI)(CI)M" | Out-Null }

# 6. Порт агента в брандмауэре (только частные сети; Tailscale-интерфейс — частная сеть)
if (-not (Get-NetFirewallRule -DisplayName 'Roy Agent' -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -DisplayName 'Roy Agent' -Direction Inbound -Protocol TCP -LocalPort 47800 `
        -Profile Private -Action Allow | Out-Null
}
# UDP-маяки поиска узлов в локальной сети
if (-not (Get-NetFirewallRule -DisplayName 'Roy Discovery' -ErrorAction SilentlyContinue)) {
    New-NetFirewallRule -DisplayName 'Roy Discovery' -Direction Inbound -Protocol UDP -LocalPort 47801 `
        -Profile Private -Action Allow | Out-Null
}

Start-Service $ServiceName
Write-Host "Готово. Служба Roy запущена ($AccountMode). Конфиг: $DataDir\config.json"
if ($LogPath) { Stop-Transcript | Out-Null }
