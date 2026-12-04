param(
    [Parameter(Mandatory)] [string] $ExecutablePath,
    [Parameter(Mandatory)] [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

$exe = (Resolve-Path -LiteralPath $ExecutablePath).Path
$output = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
$fixtureRoot = Join-Path ([System.IO.Path]::GetTempPath()) "Branchline smoke $([guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory -Path $fixtureRoot

function Initialize-Fixture([string] $Repository) {
    git init --quiet --initial-branch=main $Repository
    git -C $Repository config user.name 'Branchline Smoke Test'
    git -C $Repository config user.email 'smoke@example.invalid'
    git -C $Repository config commit.gpgsign false
    git -C $Repository config core.autocrlf false
    git -C $Repository config core.hooksPath (Join-Path $Repository '.git/disabled-hooks')
}

function New-SmallFixture([string] $Repository) {
    Initialize-Fixture $Repository
    $readme = Join-Path $Repository 'README.md'
    $sourceDirectory = Join-Path $Repository 'src'
    $null = New-Item -ItemType Directory -Path $sourceDirectory
    $source = Join-Path $sourceDirectory 'Counter.cs'
    $package = Join-Path $Repository 'package.json'
    [System.IO.File]::WriteAllText($readme, "# Branchline smoke project`n")
    git -C $Repository add README.md
    git -C $Repository commit --quiet -m 'Add project README'
    $remote = Join-Path $fixtureRoot 'small.git'
    git init --bare --quiet --initial-branch=main $remote
    git -C $Repository remote add origin $remote
    git -C $Repository push --quiet -u origin main

    [System.IO.File]::WriteAllText($source, "namespace Demo;`n`npublic record Counter(int Count);`n")
    [System.IO.File]::WriteAllText($package, '{"name":"branchline-smoke","private":true,"scripts":{"format":"node -e \"console.log(''branchline-format-smoke'')\"","test":"node --test"}}' + "`n")
    git -C $Repository add src/Counter.cs package.json
    git -C $Repository commit --quiet -m 'Add counter model'
    git -C $Repository branch sample/next
    git -C $Repository tag v0.1.0

    [System.IO.File]::WriteAllText($source, "namespace Demo;`n`npublic record Counter(int Count, int Limit);`n")
    [System.IO.File]::WriteAllText((Join-Path $Repository 'notes.txt'), "Untracked smoke test notes.`n")
}

function Write-ImportData([System.IO.TextWriter] $Writer, [string] $Value) {
    $Writer.WriteLine("data $([System.Text.Encoding]::UTF8.GetByteCount($Value))")
    $Writer.Write($Value)
    $Writer.WriteLine()
}

function Write-FixtureCommit {
    param(
        [System.IO.TextWriter] $Writer, [int] $Mark, [string] $Branch,
        [string] $Subject, [int] $ParentMark, [int] $TopicMark,
        [string] $FilePath, [string] $FileContent
    )

    $Writer.WriteLine("commit refs/heads/$Branch")
    $Writer.WriteLine("mark :$Mark")
    $Writer.WriteLine("committer Branchline Smoke Test <smoke@example.invalid> $(1700000000 + $Mark) +0000")
    Write-ImportData $Writer $Subject
    if ($ParentMark) { $Writer.WriteLine("from :$ParentMark") }
    if ($TopicMark) { $Writer.WriteLine("merge :$TopicMark") }
    if ($FilePath) {
        $Writer.WriteLine("M 100644 inline $FilePath")
        Write-ImportData $Writer $FileContent
    }
    $Writer.WriteLine()
}

function New-LargeFixture([string] $Repository, [string] $ImportPath) {
    Initialize-Fixture $Repository
    $metricPath = 'src/metrics.ts'
    $oldMetrics = (1..5200 | ForEach-Object { "export const oldMetric$_ = $_;" }) -join "`n"
    $newMetrics = (1..5200 | ForEach-Object { "export const newMetric$_ = $_;" }) -join "`n"
    $writer = [System.IO.StreamWriter]::new($ImportPath, $false, [System.Text.UTF8Encoding]::new($false))
    $writer.NewLine = "`n"
    try {
        $mark = 1
        Write-FixtureCommit -Writer $writer -Mark $mark -Branch 'main' -Subject 'Initialize benchmark' `
            -FilePath $metricPath -FileContent "$oldMetrics`n"
        $mainTip = $mark
        for ($number = 1; $number -le 640; $number++) {
            if ($number % 80 -eq 0) {
                $topicTip = ++$mark
                Write-FixtureCommit -Writer $writer -Mark $topicTip -Branch "sample/topic-$number" `
                    -Subject "Add sample topic $number" -ParentMark $mainTip -FilePath "topics/topic-$number.txt" -FileContent "Topic $number`n"
                Write-FixtureCommit -Writer $writer -Mark (++$mark) -Branch 'main' `
                    -Subject "Merge sample topic $number" -ParentMark $mainTip -TopicMark $topicTip
            } else {
                Write-FixtureCommit -Writer $writer -Mark (++$mark) -Branch 'main' `
                    -Subject "Update benchmark counter $number" -ParentMark $mainTip -FilePath 'counter.txt' -FileContent "$number`n"
            }
            $mainTip = $mark
        }
        $writer.WriteLine('done')
    } finally { $writer.Dispose() }

    $gitPath = (Get-Command git -CommandType Application | Select-Object -First 1).Source
    $import = Start-Process -FilePath $gitPath -ArgumentList @('fast-import', '--quiet') `
        -WorkingDirectory $Repository -RedirectStandardInput $ImportPath -NoNewWindow -Wait -PassThru
    if ($import.ExitCode -ne 0) { throw "Git fast-import exited with code $($import.ExitCode)." }
    git -C $Repository reset --hard --quiet main
    [System.IO.File]::WriteAllText((Join-Path $Repository $metricPath), "$newMetrics`n")

    $commits = [int](git -C $Repository rev-list --count HEAD)
    $merges = [int](git -C $Repository rev-list --count --merges HEAD)
    $numstat = git -C $Repository diff --numstat -- $metricPath
    if ($commits -ne 649 -or $merges -ne 8 -or $numstat -notmatch '^5200\s+5200\s+src/metrics\.ts$') {
        throw "Unexpected large fixture ($commits commits, $merges merges, diff: $numstat)."
    }
}

function Invoke-Smoke([string] $Repository, [switch] $Large) {
    $prefix = if ($Large) { 'large-' } else { '' }
    $report = Join-Path $output "${prefix}report.json"
    $screenshot = Join-Path $output "${prefix}screenshot.png"
    $stdout = Join-Path $output "${prefix}stdout.log"
    $stderr = Join-Path $output "${prefix}stderr.log"
    $smokeArguments = @('--smoke-test', "`"$Repository`"", "`"$report`"", "`"$screenshot`"")
    if ($Large) { $smokeArguments += 'large' }
    $process = Start-Process -FilePath $exe -ArgumentList $smokeArguments `
        -RedirectStandardOutput $stdout -RedirectStandardError $stderr -Wait -PassThru

    if (Test-Path -LiteralPath $report) {
        Get-Content -LiteralPath $report -Raw
    }
    if ($process.ExitCode -ne 0) {
        Get-Content -LiteralPath $stderr
        throw "Branchline smoke test exited with code $($process.ExitCode)."
    }

    Get-Content -LiteralPath $report -Raw | ConvertFrom-Json | Out-Null
    if (-not (Test-Path -LiteralPath $screenshot -PathType Leaf)) {
        throw 'Branchline did not capture the smoke-test window.'
    }
}

try {
    $small = Join-Path $fixtureRoot 'small'
    New-SmallFixture $small
    $secondary = Join-Path $fixtureRoot 'Release operations dashboard'
    git clone --quiet --local $small $secondary
    git -C $secondary switch --quiet --create 'feature/refine-release-notes-and-download-links'
    Invoke-Smoke $small

    $large = Join-Path $fixtureRoot 'large'
    New-LargeFixture $large (Join-Path $fixtureRoot 'fixture.fast-import')
    Invoke-Smoke $large -Large
}
finally {
    Remove-Item -LiteralPath $fixtureRoot -Recurse -Force
}
