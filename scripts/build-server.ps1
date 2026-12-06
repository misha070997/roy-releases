<#
  Сборка серверного архива (запускать на мощном ПК из корня проекта, Docker не нужен).
  Агент публикуется под Linux (Alpine, musl) одним файлом; образ контейнера
  собирается уже на сервере из этого файла (см. deploy\server\README.txt).

  -Arch x64 | arm64 — архитектура сервера (большинство Synology Plus — x64).
#>
param([ValidateSet('x64', 'arm64')][string]$Arch = 'x64')

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$stage = Join-Path $root "out\server\tailsync-server"
if (Test-Path (Join-Path $root 'out\server')) { Remove-Item (Join-Path $root 'out\server') -Recurse -Force }

dotnet publish "$root\src\TailSync.Agent\TailSync.Agent.csproj" -c Release -r "linux-musl-$Arch" `
    --self-contained true -p:PublishSingleFile=true -p:PublishTrimmed=true -p:PublishAot=false `
    -o "$stage\app"
if ($LASTEXITCODE) { throw 'Сборка агента под Linux не удалась' }

Get-ChildItem "$stage\app" -Filter *.pdb | Remove-Item
Copy-Item "$root\deploy\server\*" $stage -Recurse
Copy-Item "$root\THIRD-PARTY-NOTICES.md" $stage

$zip = Join-Path $root "out\tailsync-server-$Arch.zip"
Compress-Archive -Path "$stage\*" -DestinationPath $zip -Force
Write-Host "Готово: $zip"
