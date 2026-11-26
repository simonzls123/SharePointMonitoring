$ErrorActionPreference = "Stop"

$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
Push-Location $root
try {
    pnpm prepare:office
    if ($LASTEXITCODE -ne 0) { throw "prepare:office failed" }

    pnpm build
    if ($LASTEXITCODE -ne 0) { throw "Next static build failed" }

    $editor = Join-Path $root "out\editor.html"
    $wordShell = Join-Path $root "public\local-office\web-apps\apps\documenteditor\main\app.js"
    $x2tWasm = Join-Path $root "public\x2t\x2t.wasm"
    foreach ($required in @($editor, $wordShell, $x2tWasm)) {
        if (-not (Test-Path $required)) {
            throw "Missing build output: $required"
        }
    }
}
finally {
    Pop-Location
}

