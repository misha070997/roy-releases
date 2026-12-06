#requires -RunAsAdministrator
<#
  Удаляет службу Roy. Папки синхронизации и config.json НЕ трогает.
  -RemoveServiceAccount — дополнительно удалить скрытую учётку roy-svc.
#>
param([switch]$RemoveServiceAccount)

$ErrorActionPreference = 'Stop'
if (Get-Service Roy -ErrorAction SilentlyContinue) {
    Stop-Service Roy -Force -ErrorAction SilentlyContinue
    sc.exe delete Roy | Out-Null
    Write-Host 'Служба Roy удалена.'
}

if ($RemoveServiceAccount -and (Get-LocalUser roy-svc -ErrorAction SilentlyContinue)) {
    Remove-LocalUser roy-svc
    Remove-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon\SpecialAccounts\UserList' `
        -Name roy-svc -ErrorAction SilentlyContinue
    Write-Host 'Учётка roy-svc удалена.'
}
