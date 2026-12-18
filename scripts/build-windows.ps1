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

dotnet publish "$root\src\Roy.App\Roy.App.csproj" -c Release -r win-x64 `
    -p:Platform=x64 -o "$out\app"
if ($LASTEXITCODE) { throw 'Сборка приложения не удалась' }

Copy-Item "$root\deploy\windows\*.ps1" "$out\agent\"
Copy-Item "$root\THIRD-PARTY-NOTICES.md" $out
Get-ChildItem "$out\agent" -Filter *.pdb | Remove-Item
# Этап 7: номер версии для раздачи обновлений из окна
([xml](Get-Content "$root\Directory.Build.props")).Project.PropertyGroup.Version | Set-Content "$out\version.txt" -Encoding ascii

Compress-Archive -Path "$out\*" -DestinationPath "$root\out\roy-windows.zip" -Force
Write-Host "Готово: $root\out\roy-windows.zip"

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
