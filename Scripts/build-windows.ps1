# Run with PowerShell 7 on a Windows SDK development machine.
[CmdletBinding(DefaultParameterSetName = 'Existing')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Existing')][string]$SigningThumbprint,
    [Parameter(Mandatory, ParameterSetName = 'Test')][switch]$CreateTestCertificate,
    [switch]$Smoke,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../build/windows')
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$output = [IO.Directory]::CreateDirectory($OutputDirectory).FullName
$staging = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) ("shizi-" + [guid]::NewGuid()))).FullName
try {
    $sdk = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin'
    $nativeArch = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
    $tools = foreach ($version in (Get-ChildItem $sdk -Directory | Where-Object Name -match '^10\.' | Sort-Object { [version]$_.Name } -Descending)) {
        foreach ($arch in (@($nativeArch, 'x64') | Select-Object -Unique)) {
            $dir = Join-Path $version.FullName $arch
            if ((Test-Path "$dir/makeappx.exe") -and (Test-Path "$dir/signtool.exe")) { $dir }
        }
    }
    $tools = $tools | Select-Object -First 1
    if (!$tools) { throw 'Install the Windows SDK with MakeAppx and SignTool.' }
    $project = Join-Path $root 'Windows/Shizi/Shizi.csproj'
    & dotnet publish $project -c Release -r win-x64 --self-contained true -o $staging "-p:ShiziSmoke=$($Smoke.IsPresent)" -p:DebugType=None -p:DebugSymbols=false
    if ($LASTEXITCODE) { throw "dotnet publish failed ($LASTEXITCODE)" }
    Copy-Item "$root/Windows/Packaging/Assets" $staging -Recurse
    Copy-Item "$root/LICENSE" $staging
    [xml]$manifest = Get-Content "$root/Windows/Packaging/AppxManifest.xml" -Raw -Encoding UTF8
    $identity = $manifest.Package.Identity
    $filename = 'Shizi-1.0.0-Windows-x64'
    if ($Smoke) {
        $identity.SetAttribute('Name', 'MingxAI.Shizi.Smoke')
        $filename += '-smoke'
    }
    $manifest.Save((Join-Path $staging 'AppxManifest.xml'))
    $package = Join-Path $output "$filename.msix"
    & "$tools/makeappx.exe" pack /d $staging /p $package /o
    if ($LASTEXITCODE) { throw "MakeAppx failed ($LASTEXITCODE)" }
    if ($CreateTestCertificate) {
        $cert = New-SelfSignedCertificate -Type Custom -Subject $identity.Publisher -CertStoreLocation Cert:\CurrentUser\My -KeyUsage DigitalSignature -HashAlgorithm SHA256 -KeyLength 3072 -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddYears(3) -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
    } else {
        $cert = Get-Item "Cert:\CurrentUser\My\$SigningThumbprint"
    }
    if ($cert.Subject -cne $identity.Publisher) { throw 'Signing certificate subject must match the manifest Publisher.' }
    & "$tools/signtool.exe" sign /fd SHA256 /s My /sha1 $cert.Thumbprint $package
    if ($LASTEXITCODE) { throw "SignTool failed ($LASTEXITCODE)" }
    Export-Certificate -Cert $cert -FilePath (Join-Path $output 'Shizi-Publisher.cer') -Force | Out-Null
    Get-FileHash -Algorithm SHA256 $package
} finally {
    Remove-Item -LiteralPath $staging -Force -Recurse
}
