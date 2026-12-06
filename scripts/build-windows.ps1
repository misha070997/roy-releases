<#
  Сборка для Windows (запускать на мощном ПК из корня проекта).
  Результат: out\windows\ — TailSync.Agent.exe (Native AOT, одна папка),
             TailSync (приложение в трее), скрипты установки службы.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'out\windows'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }

dotnet publish "$root\src\TailSync.Agent\TailSync.Agent.csproj" -c Release -r win-x64 `
    -p:PublishAot=true -o "$out\agent"
if ($LASTEXITCODE) { throw 'Сборка агента не удалась' }

dotnet publish "$root\src\TailSync.App\TailSync.App.csproj" -c Release -r win-x64 `
    -p:Platform=x64 -o "$out\app"
if ($LASTEXITCODE) { throw 'Сборка приложения не удалась' }

Copy-Item "$root\deploy\windows\*.ps1" "$out\agent\"
Copy-Item "$root\THIRD-PARTY-NOTICES.md" $out
Get-ChildItem "$out\agent" -Filter *.pdb | Remove-Item

Compress-Archive -Path "$out\*" -DestinationPath "$root\out\tailsync-windows.zip" -Force
Write-Host "Готово: $root\out\tailsync-windows.zip"
