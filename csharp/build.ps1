# Builds HardwareManager.exe with the C# compiler that ships with Windows. Nothing to install.
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
& $csc /nologo /target:winexe /platform:x64 /optimize+ /out:"$PSScriptRoot\HardwareManager.exe" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    "$PSScriptRoot\App.cs" "$PSScriptRoot\Sampler.cs" "$PSScriptRoot\Doctor.cs"
