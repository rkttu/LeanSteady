#Requires -Version 7.2
[CmdletBinding()]
param(
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '../.artifacts')
)

$ErrorActionPreference = 'Stop'
$release = 'v0.3.0-261202-b033dc7'
$asset = 'unkernel-up.wasm'
$expectedHash = '99e7672c4a0e9f8682cccc1b8867577b08c77b550d63d4e2866ad32021e8082a'
$output = New-Item -ItemType Directory -Path $OutputDirectory -Force
$stage = New-Item -ItemType Directory -Path (Join-Path $output.FullName ([guid]::NewGuid().ToString('N')))
$toolchain = Join-Path $output.FullName 'toolchain'
$npm = if ($IsWindows) { 'npm.cmd' } else { 'npm' }

function Invoke-Tool {
    param([string] $Executable, [string[]] $Arguments)

    & $Executable @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Executable exited with code $LASTEXITCODE."
    }
}

try {
    $source = Join-Path $stage.FullName $asset
    $initrd = Join-Path $stage.FullName 'initrd'
    $memoryModule = Join-Path $stage.FullName 'asyncify-memory.wasm'
    $merged = Join-Path $stage.FullName 'merged.wasm'
    $instrumented = Join-Path $stage.FullName 'unkernel-asyncify.wasm'

    $uri = "https://github.com/pithings/unkernel/releases/download/$release/$asset"
    try {
        Invoke-WebRequest -Uri $uri -OutFile $source
    }
    catch {
        $curl = Get-Command curl -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $curl) { throw }

        Write-Warning "PowerShell download failed. Retrying with curl."
        Invoke-Tool $curl.Source @('--fail', '--location', '--silent', '--show-error', '--retry', '2', '--output', $source, $uri)
    }
    $actualHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
    if ($actualHash -ne $expectedHash) {
        throw "Unexpected SHA-256 for ${asset}: $actualHash"
    }

    Invoke-Tool $npm @('install', '--prefix', $toolchain, '--no-save', '--no-audit', '--no-fund', '--ignore-scripts', 'binaryen@132.0.0')
    $binaryen = Join-Path $toolchain 'node_modules/binaryen/bin'
    $extract = @'
const fs = require('node:fs');
const kernel = new WebAssembly.Module(fs.readFileSync(process.argv[1]));
const [initrd] = WebAssembly.Module.customSections(kernel, 'unkernel.initrd');
if (!initrd?.byteLength) throw new Error('Missing bundled initramfs');
fs.writeFileSync(process.argv[2], Buffer.from(initrd));
'@

    Invoke-Tool 'node' @('-e', $extract, $source, $initrd)
    Invoke-Tool 'node' @((Join-Path $binaryen 'wasm-as'), (Join-Path $PSScriptRoot 'asyncify-memory.wat'), '--enable-multimemory', '-o', $memoryModule)
    Invoke-Tool 'node' @((Join-Path $binaryen 'wasm-merge'), $source, 'kernel', $memoryModule, 'adapter', '--enable-multimemory', '-o', $merged)
    Invoke-Tool 'node' @((Join-Path $binaryen 'wasm-opt'), $merged, '--enable-multimemory', '--asyncify',
        '--pass-arg=asyncify-imports@unkernel.wasm_switch_to', '--pass-arg=asyncify-memory@poc_asyncify_memory', '-o', $instrumented)

    $boot = New-Item -ItemType Directory -Path (Join-Path $output.FullName 'boot') -Force
    Move-Item -LiteralPath $initrd -Destination (Join-Path $boot.FullName 'initrd') -Force
    Move-Item -LiteralPath $instrumented -Destination $output.FullName -Force
    Move-Item -LiteralPath $source -Destination $output.FullName -Force
    Write-Output "Prepared unkernel $release in $($output.FullName)."
}
finally {
    $stagePath = (Resolve-Path -LiteralPath $stage.FullName).ProviderPath
    if ([IO.Path]::GetDirectoryName($stagePath) -eq $output.FullName) {
        Remove-Item -LiteralPath $stagePath -Recurse -Force
    }
}
