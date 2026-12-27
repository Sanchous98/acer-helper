#Requires -RunAsAdministrator
# Unplug the monitor from the affected USB-C port before running this.
# Only restart the failed lighting device. Do not reset the parent I2C bus.
$ErrorActionPreference = 'Stop'
if ((Get-CimInstance Win32_ComputerSystem).Model -notmatch '\bAN18-61\b') {
    throw 'Only tested on Acer Nitro AN18-61.'
}
$ene = @(Get-PnpDevice -PresentOnly -InstanceId 'ACPI\ENEK5130\*')
if ($ene.Count -ne 1) { throw 'Expected exactly one ENEK5130 device.' }
if ($ene[0].Problem -eq 10) {
    & "$env:SystemRoot\System32\pnputil.exe" /restart-device $ene[0].InstanceId
    if ($LASTEXITCODE -ne 0) { throw "Device restart failed: $LASTEXITCODE" }
}
$hid = Get-PnpDevice -PresentOnly -Status OK -InstanceId 'HID\ENEK5130\*' -ErrorAction SilentlyContinue
if (!$hid) { throw 'ENE HID unavailable. Disconnect the affected USB-C cable before retrying.' }
Write-Output 'ENE HID is available. Reapply your colour in AcerHelper.'
