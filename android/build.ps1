<#
  Builds android\build\Ferry.apk with the Android SDK's own tools. ..\build.ps1 then puts it inside Ferry.exe.

  The signing key is made on first use in %USERPROFILE%\.ferry-android. Keep a copy of that folder:
  phones only accept an update that was signed with the same key.
#>
param([string]$Sdk = "$env:LOCALAPPDATA\Android\Sdk", [string]$Java = "$env:ProgramFiles\Android\Android Studio\jbr")
$ErrorActionPreference = 'Stop'
# These tools write notes to the error stream, so only the exit code counts.
function Invoke-Tool([string]$What, [string]$Program, [string[]]$Arguments) {
    $ErrorActionPreference = 'Continue'
    $said = & $Program @Arguments 2>&1 | ForEach-Object { "$_" }
    if ($LASTEXITCODE -ne 0) { throw "$What failed.`n$($said -join "`n")" }
}
$version = '0.2.0'; $number = 2

Push-Location $PSScriptRoot
try {
    $tools = Get-ChildItem "$Sdk\build-tools" | Sort-Object { [version]$_.Name } | Select-Object -Last 1 -ExpandProperty FullName
    $platform = Get-ChildItem "$Sdk\platforms\android-*\android.jar" | Sort-Object { [double]($_.Directory.Name -replace '[^\d.]') } | Select-Object -Last 1 -ExpandProperty FullName
    if (-not $tools -or -not $platform) { throw "The Android SDK was not found in $Sdk." }
    $env:JAVA_HOME = $Java; $env:PATH = "$Java\bin;$env:PATH"

    if (Test-Path build) { Remove-Item build -Recurse -Force }
    New-Item -ItemType Directory build\gen, build\classes | Out-Null
    Invoke-Tool 'Resources' "$tools\aapt2.exe" @('compile', '--dir', 'res', '-o', 'build\res.zip')
    Invoke-Tool 'Packing' "$tools\aapt2.exe" @('link', '-o', 'build\app.zip', '-I', $platform, '--manifest', 'AndroidManifest.xml', '--java', 'build\gen',
        '--min-sdk-version', '26', '--target-sdk-version', '34', '--version-code', "$number", '--version-name', $version, 'build\res.zip')
    $sources = Get-ChildItem src, build\gen -Recurse -Filter *.java | ForEach-Object FullName
    Invoke-Tool 'Compiling' "$Java\bin\javac.exe" (@('-nowarn', '-encoding', 'UTF-8', '-Xlint:-options', '-source', '8', '-target', '8', '-bootclasspath', "$platform;$tools\core-lambda-stubs.jar", '-d', 'build\classes') + $sources)
    Invoke-Tool 'Classes' "$Java\bin\jar.exe" @('cf', 'build\classes.jar', '-C', 'build\classes', '.')
    Invoke-Tool 'Converting' "$tools\d8.bat" @('--release', '--min-api', '26', '--lib', $platform, '--output', 'build', 'build\classes.jar')
    Invoke-Tool 'Adding code' "$Java\bin\jar.exe" @('uf', 'build\app.zip', '-C', 'build', 'classes.dex')
    Invoke-Tool 'Aligning' "$tools\zipalign.exe" @('-f', '4', 'build\app.zip', 'build\aligned.apk')

    $keys = "$env:USERPROFILE\.ferry-android"
    if (-not (Test-Path "$keys\ferry.jks")) {
        New-Item -ItemType Directory -Force $keys | Out-Null
        $bytes = New-Object byte[] 24; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
        [IO.File]::WriteAllText("$keys\password.txt", [Convert]::ToBase64String($bytes))
        Invoke-Tool 'Making the key' "$Java\bin\keytool.exe" @('-genkeypair', '-keystore', "$keys\ferry.jks", '-alias', 'ferry', '-keyalg', 'RSA', '-keysize', '3072',
            '-validity', '10950', '-dname', 'CN=Ferry', '-storepass:file', "$keys\password.txt")
    }
    Invoke-Tool 'Signing' "$tools\apksigner.bat" @('sign', '--ks', "$keys\ferry.jks", '--ks-key-alias', 'ferry', '--ks-pass', "file:$keys\password.txt", '--out', 'build\Ferry.apk', 'build\aligned.apk')
    Write-Host "android\build\Ferry.apk, $([math]::Round((Get-Item build\Ferry.apk).Length / 1KB)) KB"
}
finally { Pop-Location }
