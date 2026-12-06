#requires -RunAsAdministrator
<#
  Удаляет службу TailSync. Папки синхронизации и config.json НЕ трогает.
  -RemoveServiceAccount — дополнительно удалить скрытую учётку tailsync-svc.
#>
param([switch]$RemoveServiceAccount)

$ErrorActionPreference = 'Stop'
if (Get-Service TailSync -ErrorAction SilentlyContinue) {
    Stop-Service TailSync -Force -ErrorAction SilentlyContinue
    sc.exe delete TailSync | Out-Null
    Write-Host 'Служба TailSync удалена.'
}

if ($RemoveServiceAccount -and (Get-LocalUser tailsync-svc -ErrorAction SilentlyContinue)) {
    Remove-LocalUser tailsync-svc
    Remove-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon\SpecialAccounts\UserList' `
        -Name tailsync-svc -ErrorAction SilentlyContinue
    Write-Host 'Учётка tailsync-svc удалена.'
}
