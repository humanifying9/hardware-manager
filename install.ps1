# Installs Hardware Manager for the current user and adds it to the Start menu.
param([string]$Dir = "$env:LOCALAPPDATA\Programs\HardwareManager", [switch]$NoLaunch)
$ErrorActionPreference = 'Stop'

# Find a Python 3 that has tkinter.
$python = $null
foreach ($name in 'py', 'python') {
    if (Get-Command $name -ErrorAction SilentlyContinue) {
        $found = & $name -c "import sys, tkinter; print(sys.executable)"
        if ($LASTEXITCODE -eq 0) { $python = $found; break }
    }
}
if (-not $python) { throw 'Python 3 was not found. Get it from https://www.python.org/downloads/ and run this again.' }
$pythonw = Join-Path (Split-Path $python) 'pythonw.exe'

New-Item -ItemType Directory -Force $Dir | Out-Null
Copy-Item "$PSScriptRoot\hardwaremanager.pyw", "$PSScriptRoot\winapi.py" $Dir -Force

$menu = "$env:APPDATA\Microsoft\Windows\Start Menu\Programs"
New-Item -ItemType Directory -Force $menu | Out-Null
$link = (New-Object -ComObject WScript.Shell).CreateShortcut("$menu\Hardware Manager.lnk")
$link.TargetPath = $pythonw
$link.Arguments = "`"$Dir\hardwaremanager.pyw`""
$link.WorkingDirectory = $Dir
$link.Save()

if (-not $NoLaunch) { Start-Process $pythonw "`"$Dir\hardwaremanager.pyw`"" }
Write-Host "Hardware Manager installed. Find it in the Start menu."
