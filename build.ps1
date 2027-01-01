<#
  Builds dist\Ferry.exe, one portable signed file.

  .\build.ps1                       signs with a self-signed certificate made on this PC
  .\build.ps1 -Thumbprint ABC123... signs with a real certificate (installed, or on a USB token)
  .\build.ps1 -SkipTests            skips the tests
#>
param([string]$Thumbprint, [switch]$SkipTests)
$ErrorActionPreference = 'Stop'
function Invoke-Checked([scriptblock]$Command, [string]$What) { & $Command; if ($LASTEXITCODE -ne 0) { throw "$What failed." } }

Push-Location $PSScriptRoot
try {
    if (-not $SkipTests) { Invoke-Checked { dotnet test tests -v q } 'Tests' }
    $out = Join-Path $env:TEMP 'ferry-build\portable'
    Invoke-Checked { dotnet publish app -c Release -o $out -v q } 'Build'
    $built = Join-Path $out 'Ferry.exe'

    $signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" | Sort-Object FullName | Select-Object -Last 1
    if (-not $signtool) { throw 'signtool.exe is missing. Install the Windows SDK signing tools.' }

    $selfSigned = -not $Thumbprint
    if ($selfSigned) {
        $subject = 'CN=Ferry (self-signed)'
        $cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert | Where-Object { $_.Subject -eq $subject -and $_.NotAfter -gt (Get-Date).AddDays(30) } | Select-Object -First 1
        if (-not $cert) {
            $cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject $subject -CertStoreLocation Cert:\CurrentUser\My `
                -KeyExportPolicy NonExportable -HashAlgorithm SHA256 -NotAfter (Get-Date).AddYears(3)
        }
        $Thumbprint = $cert.Thumbprint
    }
    # The timestamp keeps the signature valid after the certificate expires. Only a hash of the file is sent.
    Invoke-Checked { & $signtool.FullName sign /q /sha1 $Thumbprint /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /d Ferry $built } 'Signing'

    $signature = Get-AuthenticodeSignature $built
    if (-not $selfSigned -and $signature.Status -ne 'Valid') { throw "Windows does not trust this signature: $($signature.StatusMessage)" }

    # Replaced last, so dist always holds a complete, signed app. Retries cover a brief antivirus scan.
    New-Item -ItemType Directory -Force dist | Out-Null
    for ($try = 1; ; $try++) {
        try { Copy-Item $built dist\Ferry.exe -Force; break }
        catch [System.IO.IOException] {
            if ($try -eq 5) {
                # Windows lets a running app be renamed but not overwritten. The open copy keeps working until it is closed.
                Remove-Item dist\Ferry.old.exe -ErrorAction SilentlyContinue
                if (Test-Path dist\Ferry.old.exe) { throw 'Older copies of Ferry are still open. Close them, then run this again.' }
                Move-Item dist\Ferry.exe dist\Ferry.old.exe
                Write-Warning 'Ferry is open. Close and reopen it to use the new version.'
            }
            if ($try -gt 6) { throw }
            Start-Sleep -Seconds 1
        }
    }
    Write-Host "dist\Ferry.exe signed by $($signature.SignerCertificate.Subject)"
    if ($selfSigned) { Write-Warning 'Self-signed: other PCs will still show "unknown publisher". Use -Thumbprint with a trusted certificate to fix that.' }
}
finally { Pop-Location }
