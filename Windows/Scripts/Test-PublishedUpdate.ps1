param(
    [Parameter(Mandatory)] [ValidateSet('x64', 'arm64')] [string] $Architecture,
    [Parameter(Mandatory)] [version] $ExpectedVersion,
    [Parameter(Mandatory)] [version] $PreviousVersion
)

$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') {
    throw 'Run this test on a disposable GitHub Actions runner. Branchline saves workspace preferences on exit.'
}
if ($PreviousVersion -ge $ExpectedVersion) { throw 'The simulated installed version must precede the published version.' }

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Wait-Until($Seconds, $Message, [scriptblock] $Probe) {
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    do {
        $result = & $Probe
        if ($result) { return $result }
        Start-Sleep -Milliseconds 250
    } while ($elapsed.Elapsed.TotalSeconds -lt $Seconds)
    throw $Message
}

function Find-Control([Diagnostics.Process] $Process, [string] $Identifier, [switch] $ById) {
    $Process.Refresh()
    if ($Process.HasExited -or $Process.MainWindowHandle -eq [IntPtr]::Zero) { return }
    try {
        $window = [Windows.Automation.AutomationElement]::FromHandle($Process.MainWindowHandle)
        $property = if ($ById) {
            [Windows.Automation.AutomationElement]::AutomationIdProperty
        } else {
            [Windows.Automation.AutomationElement]::NameProperty
        }
        $condition = [Windows.Automation.PropertyCondition]::new($property, $Identifier)
        $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
    }
    catch [Windows.Automation.ElementNotAvailableException] { }
}

$root = Join-Path ([System.IO.Path]::GetTempPath()) "Branchline live update $([guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory -Path $root
$install = Join-Path $root 'Branchline'
$exe = Join-Path $install 'Branchline.exe'
$old = $null
$started = $null

try {
    $release = $null
    for ($attempt = 0; $attempt -lt 12; $attempt++) {
        try {
            $release = Invoke-RestMethod -Uri 'https://api.github.com/repos/vladboyarinov1/branchline/releases/latest' `
                -Headers @{ Accept = 'application/vnd.github+json'; 'User-Agent' = 'Branchline-Published-Update-Test' } -TimeoutSec 15
            if ($release.tag_name -eq "v$ExpectedVersion" -and ($release.assets | Where-Object name -eq 'Branchline-update.json')) { break }
        } catch { Write-Output "Waiting for the public release feed: $($_.Exception.Message)" }
        if ($attempt -lt 11) { Start-Sleep -Seconds 8 }
    }
    if ($release.tag_name -ne "v$ExpectedVersion") { throw "The public feed offered $($release.tag_name), expected v$ExpectedVersion." }
    $assetName = "Branchline-Windows-$Architecture.zip"
    $asset = $release.assets | Where-Object name -eq $assetName
    if (@($asset).Count -ne 1 -or $asset.digest -notmatch '^sha256:[0-9a-f]{64}$') {
        throw "The published $assetName has no verifiable digest."
    }
    $archive = Join-Path $root 'published.zip'
    $source = "https://github.com/vladboyarinov1/branchline/releases/download/v$ExpectedVersion/$assetName"
    Invoke-WebRequest -UseBasicParsing -Uri $source -OutFile $archive -TimeoutSec 90
    $downloadDigest = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
    if ("sha256:$downloadDigest" -ne $asset.digest) { throw 'The downloaded ZIP does not match the GitHub asset digest.' }

    $rid = "win-$Architecture"
    & dotnet publish Windows/Branchline.Windows/Branchline.Windows.csproj -c Release -r $rid --self-contained false "-p:Version=$PreviousVersion" --output $install
    if ($LASTEXITCODE -ne 0) { throw "Publishing the test predecessor failed ($LASTEXITCODE)." }
    $dll = Join-Path $install 'Branchline.dll'
    $simulatedVersion = [Reflection.AssemblyName]::GetAssemblyName($dll).Version.ToString(3)
    if ($simulatedVersion -ne $PreviousVersion.ToString(3)) { throw "The test predecessor uses version $simulatedVersion." }

    $fixtureName = 'Branchline Update Fixture'
    $fixture = Join-Path $root $fixtureName
    & git init --quiet -b main $fixture
    if ($LASTEXITCODE -ne 0) { throw "Creating the workspace fixture failed ($LASTEXITCODE)." }
    $sentinel = Join-Path $install 'keep.txt'
    Set-Content -LiteralPath $sentinel -Value 'unmanaged file'
    $old = Start-Process -FilePath $exe -ArgumentList "`"$fixture`"" -PassThru
    $null = Wait-Until 25 'The simulated predecessor did not open the fixture.' { Find-Control $old $fixtureName }
    $updateButton = Wait-Until 45 "The updater did not offer Branchline $ExpectedVersion." {
        $candidate = Find-Control $old 'BranchlineReleaseUpdate' -ById
        if ($candidate -and $candidate.Current.IsEnabled -and !$candidate.Current.IsOffscreen) { $candidate }
    }
    $invoke = $updateButton.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
    $invoke.Invoke()
    if (!$old.WaitForExit(90000)) { throw 'The predecessor did not exit after clicking Update.' }
    if ($old.ExitCode -ne 0) { throw "The predecessor exited with code $($old.ExitCode)." }

    $stage = Wait-Until 90 'The replacement did not acknowledge relaunch.' {
        Get-ChildItem -LiteralPath $install -Filter '.branchline-update-*' -Directory |
            Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'completed') } | Select-Object -First 1
    }
    $started = Get-Process -Id ([int](Get-Content -LiteralPath (Join-Path $stage.FullName 'ready') -Raw))
    if ($started.Id -eq $old.Id -or $started.Path -ne $exe) { throw 'The relaunched process does not match the updated fixture.' }
    $null = Wait-Until 25 'The relaunched app did not restore the fixture workspace.' { Find-Control $started $fixtureName }
    if ((Get-Content -LiteralPath $sentinel -Raw).Trim() -ne 'unmanaged file') { throw 'The update changed an unmanaged file.' }
    if ([Reflection.AssemblyName]::GetAssemblyName($dll).Version.ToString(3) -ne $ExpectedVersion.ToString(3)) {
        throw 'The installed assembly version does not match the published release.'
    }

    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        $entry = $zip.Entries | Where-Object { ($_.FullName -replace '\\', '/') -eq 'Branchline/Branchline.dll' }
        if (@($entry).Count -ne 1) { throw 'The published ZIP does not contain one Branchline.dll.' }
        $stream = $entry.Open()
        try { $expectedAssembly = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
        finally { $stream.Dispose() }
    } finally { $zip.Dispose() }
    if ((Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash -ne $expectedAssembly) {
        throw 'The installed assembly differs from the published ZIP.'
    }
    Write-Output "Windows $Architecture: Update offered v$ExpectedVersion, installed genuine published bytes and relaunched with the workspace restored."
}
finally {
    Get-Process Branchline -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) } |
        ForEach-Object {
            if (!$_.HasExited) { $_.Kill(); $_.WaitForExit() }
        }
    Remove-Item -LiteralPath $root -Recurse -Force
}
