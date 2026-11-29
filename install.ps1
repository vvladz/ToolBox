# Keep installer variables local when the script is invoked with iex.
& {
    [CmdletBinding()]
    param([string] $Repository = $env:TOOLBOX_REPOSITORY)
    $ErrorActionPreference = 'Stop'
    if ([Environment]::OSVersion.Platform -ne 'Win32NT' -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
        throw 'This installer requires Windows x64.'
    }

    $asset = 'toolbox-win-x64.exe'
    if (!$Repository) { $Repository = 'vvladz/ToolBox' }
    $base = "https://github.com/$Repository/releases/latest/download"
    $download = Join-Path ([IO.Path]::GetTempPath()) ("toolbox-" + [guid]::NewGuid() + '.exe')
    try {
        $sums = (Invoke-RestMethod -UseBasicParsing "$base/SHA256SUMS") -split '\r?\n'
        Invoke-WebRequest -UseBasicParsing "$base/$asset" -OutFile $download
        $expected = @($sums | ForEach-Object { if ($_.Trim() -match '^([0-9a-f]{64})\s+\*?toolbox-win-x64\.exe$') { $Matches[1] } })
        if ($expected.Count -ne 1 -or (Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -ne $expected[0]) {
            throw "SHA-256 verification failed for $asset."
        }
        & $download install
        if ($LASTEXITCODE -ne 0) { throw "ToolBox installer exited with code $LASTEXITCODE." }
    } finally {
        [IO.File]::Delete($download)
    }
} @args
if (!$?) { throw $Error[0] }
