param([Parameter(Mandatory)] [string] $PackagePath)

$ErrorActionPreference = 'Stop'
$root = Join-Path ([System.IO.Path]::GetTempPath()) "Branchline update $([guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory -Path $root
$install = Join-Path $root 'Branchline'
$sentinel = Join-Path $install 'keep.txt'
$exe = Join-Path $install 'Branchline.exe'
$helper = $null
$previous = $null

try {
    Expand-Archive -LiteralPath $PackagePath -DestinationPath $root
    $archive = (Resolve-Path -LiteralPath $PackagePath).ProviderPath
    $verify = Start-Process -FilePath $exe -ArgumentList @('--verify-update-package', "`"$archive`"") -PassThru
    if (!$verify.WaitForExit(20000) -or $verify.ExitCode -ne 0) { throw 'The packaged ZIP was rejected by the in-app extractor.' }
    Set-Content -LiteralPath $sentinel -Value 'unmanaged file'
    $stage = Join-Path $install ".branchline-update-$([guid]::NewGuid().ToString('N'))"
    $payload = Join-Path $stage 'payload'
    $bootstrap = Join-Path $stage 'helper'
    $null = New-Item -ItemType Directory -Path $payload, $bootstrap
    $packageFiles = Get-ChildItem -LiteralPath $install -File | Where-Object Name -ne 'keep.txt'
    foreach ($file in $packageFiles) {
        Copy-Item -LiteralPath $file.FullName -Destination $payload
        Copy-Item -LiteralPath $file.FullName -Destination $bootstrap
    }
    Set-Content -LiteralPath (Join-Path $payload 'update-smoke.txt') -Value 'installed by helper'
    $previous = Start-Process -FilePath $exe -PassThru
    $helper = Start-Process -FilePath (Join-Path $bootstrap 'Branchline.exe') -ArgumentList @('--apply-release', $previous.Id) -PassThru
    Start-Sleep -Milliseconds 250
    if ($helper.HasExited) { throw 'The updater did not wait for the running application.' }
    $previous.Kill()
    $previous.WaitForExit()
    if (!$helper.WaitForExit(60000)) { throw 'The updater timed out.' }
    if ($helper.ExitCode -ne 0) { throw "The updater exited with code $($helper.ExitCode)." }
    if (!(Test-Path -LiteralPath (Join-Path $stage 'completed'))) { throw 'The new application did not acknowledge startup.' }
    if ((Get-Content -LiteralPath $sentinel -Raw).Trim() -ne 'unmanaged file') { throw 'The update touched an unmanaged file.' }
    if (!(Test-Path -LiteralPath (Join-Path $install 'update-smoke.txt'))) { throw 'The helper did not install a new package file.' }
    $started = Get-Process -Id ([int](Get-Content -LiteralPath (Join-Path $stage 'ready') -Raw))
    if ($started.Path -ne $exe) { throw 'The replacement did not launch from the installation directory.' }
    Write-Output 'Updater waited for shutdown, preserved unmanaged files, and relaunched the installed build.'
}
finally {
    if ($helper -and !$helper.HasExited) { $helper.Kill(); $helper.WaitForExit() }
    if ($previous -and !$previous.HasExited) { $previous.Kill(); $previous.WaitForExit() }
    Get-Process Branchline -ErrorAction SilentlyContinue | Where-Object Path -eq $exe | ForEach-Object { $_.Kill(); $_.WaitForExit() }
    Remove-Item -LiteralPath $root -Recurse -Force
}
