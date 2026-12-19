param(
    [Parameter(Mandatory)][string]$SourceDir,
    [Parameter(Mandatory)][string]$ToolchainRoot,
    [Parameter(Mandatory)][string]$OutputPath
)
$ErrorActionPreference = 'Stop'
$env:GOROOT = Join-Path $ToolchainRoot 'go1268'
$env:GOPATH = Join-Path $ToolchainRoot 'gopath'
$env:GOOS = 'windows'
$env:GOARCH = 'amd64'
$env:CGO_ENABLED = '0'
$env:Path = "$env:GOROOT/bin;$env:Path"
$tagLine = Get-Content (Join-Path $SourceDir 'Makefile.lx') |
    Where-Object { $_ -match '^LX_TAGS \?= ' } | Select-Object -First 1
if (!$tagLine) { throw 'Canonical desktop build tags not found' }
$tags = $tagLine -replace '^LX_TAGS \?= ', ''
Push-Location -LiteralPath $SourceDir
try {
    & "$env:GOROOT/bin/go.exe" build -trimpath -buildvcs=false -tags $tags `
        -ldflags '-X github.com/sagernet/sing-box/constant.Version=1.14.3-lx.23-custom -checklinkname=0 -s -w -buildid=' `
        -o $OutputPath ./cmd/sing-box
    if ($LASTEXITCODE -ne 0) { throw "Windows core build failed: $LASTEXITCODE" }
    & $OutputPath version
    if ($LASTEXITCODE -ne 0) { throw 'Built core did not start' }
    Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256
} finally { Pop-Location }
