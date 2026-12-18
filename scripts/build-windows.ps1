<#
  Сборка для Windows (запускать на мощном ПК из корня проекта).
  Результат: out\windows\ — Roy.Agent.exe (Native AOT, одна папка),
             Roy (приложение в трее), скрипты установки службы.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'out\windows'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }

dotnet publish "$root\src\Roy.Agent\Roy.Agent.csproj" -c Release -r win-x64 `
    -p:PublishAot=true -o "$out\agent"
if ($LASTEXITCODE) { throw 'Сборка агента не удалась' }

# Значок в трее (Roy.exe): маленький Native AOT, окно — веб-страница службы в Edge
dotnet publish "$root\src\Roy.Tray\Roy.Tray.csproj" -c Release -r win-x64 `
    -p:PublishAot=true -o "$out\app"
if ($LASTEXITCODE) { throw 'Сборка значка в трее не удалась' }
Get-ChildItem "$out\app" -Filter *.pdb | Remove-Item

Copy-Item "$root\deploy\windows\*.ps1" "$out\agent\"
Copy-Item "$root\THIRD-PARTY-NOTICES.md" $out
Get-ChildItem "$out\agent" -Filter *.pdb | Remove-Item
# Этап 7: номер версии для раздачи обновлений из окна
([xml](Get-Content "$root\Directory.Build.props")).Project.PropertyGroup.Version | Set-Content "$out\version.txt" -Encoding ascii

Compress-Archive -Path "$out\*" -DestinationPath "$root\out\roy-windows.zip" -Force
Write-Host "Готово: $root\out\roy-windows.zip"

# Переносная версия: те же файлы + portable.txt (данные в папке data, без службы и установки)
$pt = Join-Path $root "out\portable\Roy"
if (Test-Path (Split-Path $pt)) { Remove-Item (Split-Path $pt) -Recurse -Force }
New-Item -ItemType Directory $pt | Out-Null
Copy-Item "$out\agent", "$out\app", "$out\THIRD-PARTY-NOTICES.md", "$out\version.txt" $pt -Recurse
Get-ChildItem "$pt\agent" -Filter *.ps1 | Remove-Item
@"
Roy — переносная версия.
Запуск: app\Roy.exe. Установка и права администратора не нужны.
Настройки и служебные данные — в папке data рядом с этим файлом.
Агент работает, пока Roy открыт в трее (после перезагрузки ПК запустите Roy снова).
Не удаляйте этот файл: по нему Roy понимает, что он переносной.
"@ | Set-Content "$pt\portable.txt" -Encoding utf8
Compress-Archive -Path $pt -DestinationPath "$root\out\RoyPortable.zip" -Force
Write-Host "Готово: $root\out\RoyPortable.zip"

# Установщик RoySetup.exe (Inno Setup 6). Если его нет — ставим через choco (есть на раннерах GitHub).
$iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc -and (Get-Command choco -ErrorAction SilentlyContinue)) {
    choco install innosetup -y --no-progress | Out-Host
    $iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
        Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $iscc) { throw 'Не найден Inno Setup 6 (ISCC.exe)' }
$ver = (Get-Content "$out\version.txt").Trim()
& $iscc "/DAppVersion=$ver" "$root\deploy\windows\roy.iss"
if ($LASTEXITCODE) { throw 'Сборка установщика не удалась' }
Write-Host "Готово: $root\out\RoySetup.exe"
