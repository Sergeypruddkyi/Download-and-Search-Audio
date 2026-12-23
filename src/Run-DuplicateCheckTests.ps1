$ErrorActionPreference = 'Stop'
$workspace = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $workspace 'tests\DuplicateCheckTests\DuplicateCheckTests.csproj'
$obj = Join-Path $PSScriptRoot 'obj'
[void][IO.Directory]::CreateDirectory($obj)
if ((Get-Item -LiteralPath $obj -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
    throw 'The test scratch parent must be a local directory inside src.'
}

$scratch = Join-Path $obj ('verification-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($scratch)
$previousTemp = $env:TEMP
$previousTmp = $env:TMP
try {
    $env:TEMP = $scratch
    $env:TMP = $scratch
    dotnet run --project $project --configuration Release --disable-build-servers --artifacts-path (Join-Path $scratch 'artifacts')
    if ($LASTEXITCODE -ne 0) {
        throw "DuplicateCheckTests exited with code $LASTEXITCODE."
    }
}
finally {
    $env:TEMP = $previousTemp
    $env:TMP = $previousTmp
    $resolved = (Resolve-Path -LiteralPath $scratch).Path
    if (!$resolved.Equals($scratch, [StringComparison]::OrdinalIgnoreCase) -or
        !$resolved.StartsWith($obj + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
        ((Get-Item -LiteralPath $resolved -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected test scratch path: $resolved"
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
