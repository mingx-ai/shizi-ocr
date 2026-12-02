# Installs and exercises both packages on a disposable Windows test machine.
param([Parameter(Mandatory)][string]$ReleaseDir, [Parameter(Mandatory)][string]$SmokeDir)
$ErrorActionPreference = 'Stop'
$cert = Import-Certificate -FilePath (Join-Path $ReleaseDir 'Shizi-Publisher.cer') -CertStoreLocation Cert:\LocalMachine\TrustedPeople
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
[ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IApplicationActivationManager {
    [PreserveSig] int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string app, [MarshalAs(UnmanagedType.LPWStr)] string arguments, uint options, out uint pid);
}
public static class ShiziActivation {
    public static int Start(string id, string arguments) {
        var type = Type.GetTypeFromCLSID(new Guid("45ba127d-10a8-46ea-8ab7-56ea9078943c"), true);
        object instance = Activator.CreateInstance(type);
        try {
            uint pid;
            Marshal.ThrowExceptionForHR(((IApplicationActivationManager)instance).ActivateApplication(id, arguments, 0, out pid));
            return checked((int)pid);
        } finally { Marshal.ReleaseComObject(instance); }
    }
}
'@
$installed = @()
try {
    foreach ($item in @(@{ dir = $ReleaseDir; name = 'MingxAI.Shizi' }, @{ dir = $SmokeDir; name = 'MingxAI.Shizi.Smoke' })) {
        $msix = Get-ChildItem $item.dir -Filter '*.msix' | Select-Object -First 1
        Add-AppxPackage -Path $msix.FullName
        $package = Get-AppxPackage -Name $item.name -ErrorAction Stop
        $installed += $package.PackageFullName
        $report = Join-Path $env:LOCALAPPDATA "Packages/$($package.PackageFamilyName)/LocalState/smoke.txt"
        if ($item.name -like '*.Smoke' -and (Test-Path $report)) { Remove-Item -LiteralPath $report }
        $argsForApp = if ($item.name -like '*.Smoke' -and $env:GITHUB_ACTIONS -eq 'true' -and $env:RUNNER_ENVIRONMENT -eq 'github-hosted') { '--ci-disposable-desktop' } else { '' }
        $appPid = [ShiziActivation]::Start("$($package.PackageFamilyName)!Shizi", $argsForApp)
        if ($item.name -eq 'MingxAI.Shizi') {
            $process = Get-Process -Id $appPid
            if (!$process.WaitForInputIdle(30000)) { throw 'Installed release window did not start.' }
            for ($i = 0; $i -lt 60 -and $process.MainWindowHandle -eq [IntPtr]::Zero -and !$process.HasExited; $i++) {
                Start-Sleep -Milliseconds 250
                $process.Refresh()
            }
            if ($process.HasExited -or $process.MainWindowHandle -eq [IntPtr]::Zero) { throw 'Missing release window.' }
            Write-Host "PASS Installed release opened: $($process.MainWindowTitle)"
            $null = $process.CloseMainWindow()
            if (!$process.WaitForExit(10000)) { throw 'Release window did not close.' }
        } else {
            for ($i = 0; $i -lt 120 -and !(Test-Path $report); $i++) { Start-Sleep -Seconds 1 }
            if (!(Test-Path $report)) { throw 'Packaged OCR smoke did not produce a report.' }
            $lines = @(Get-Content $report -Encoding UTF8)
            $lines | Write-Host
            if ($lines[0] -ne 'PASS') { throw 'Packaged OCR test failed.' }
            if ($argsForApp -and !($lines -like 'PASS actual screen picker*')) { throw 'CI desktop picker check was skipped.' }
            if ($env:GITHUB_REF -like 'refs/tags/windows-v*' -and !($lines -like 'PASS Chinese OCR*')) { throw 'Release needs the Chinese OCR check.' }
        }
    }
} finally {
    foreach ($packageName in $installed) { Remove-AppxPackage $packageName }
    Remove-Item -LiteralPath "Cert:\LocalMachine\TrustedPeople\$($cert.Thumbprint)" -ErrorAction SilentlyContinue
}
