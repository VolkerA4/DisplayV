# Removes the Display V Xbox Game Bar widget and the certificate Install.ps1 trusted.
# Right-click this file and choose "Run with PowerShell".
$ErrorActionPreference = 'Stop'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$isAdmin = ([Security.Principal.WindowsPrincipal]$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Start-Process powershell -Verb RunAs -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
    exit
}

$here = Split-Path -Parent $PSCommandPath
try {
    Get-Process DisplayV, DisplayVHelper -ErrorAction SilentlyContinue | Stop-Process -Force

    $installed = Get-AppxPackage -Name 'DisplayV'
    if ($installed) {
        Write-Host 'Removing Display V...'
        $installed | Remove-AppxPackage
    } else {
        Write-Host 'Display V is not installed.'
    }

    $cert = Join-Path $here 'DisplayV.cer'
    if (Test-Path $cert) {
        $thumbprint = (New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 $cert).Thumbprint
        $stored = Get-ChildItem Cert:\LocalMachine\TrustedPeople | Where-Object Thumbprint -eq $thumbprint
        if ($stored) {
            Write-Host 'Removing the trusted Display V certificate...'
            $stored | Remove-Item
        }
    }
    Write-Host 'Done.' -ForegroundColor Green
} catch {
    Write-Host "Uninstall failed: $($_.Exception.Message)" -ForegroundColor Red
}
Read-Host 'Press Enter to close'
