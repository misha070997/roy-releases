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
