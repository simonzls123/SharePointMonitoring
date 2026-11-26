$ErrorActionPreference = "Stop"

$root = (Resolve-Path (Join-Path $PSScriptRoot "..\..\..")).Path
$project = Join-Path $root "src\DocPreview.Rust"
$cargo = Join-Path $env:USERPROFILE ".cargo\bin\cargo.exe"
if (-not (Test-Path $cargo)) {
    $cargo = "cargo"
}

Push-Location $project
try {
    & $cargo fmt --check
    if ($LASTEXITCODE -ne 0) { throw "Rust formatting check failed" }

    & $cargo test
    if ($LASTEXITCODE -ne 0) { throw "Rust tests failed" }

    & $cargo build --release
    if ($LASTEXITCODE -ne 0) { throw "Rust release build failed" }
}
finally {
    Pop-Location
}

$binary = Join-Path $project "target\release\docpreview-gateway.exe"
if (-not (Test-Path $binary)) {
    throw "Missing Rust binary: $binary"
}
Write-Host "Built $binary"

