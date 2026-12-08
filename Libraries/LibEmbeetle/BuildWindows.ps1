#Requires -Version 7
[CmdletBinding()]
param(
    [string]$CMake = 'cmake',
    [string]$PkgConfig = 'pkg-config',
    [string]$VcpkgRoot,
    [ValidateRange(1, [int]::MaxValue)]
    [int]$Parallel = 12
)

$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$build = Join-Path $repository 'Build/embeetle-windows'
$manifestDirectory = Join-Path $repository 'Build/embeetle-manifest'
$overlays = Join-Path $repository 'Meta/CMake/vcpkg/overlay-ports'
$cmakePath = (Get-Command $CMake -CommandType Application | Select-Object -First 1).Source
$pkgConfigPath = (Get-Command $PkgConfig -CommandType Application | Select-Object -First 1).Source
$ninjaPath = (Get-Command ninja -CommandType Application | Select-Object -First 1).Source
if (-not $VcpkgRoot) { $VcpkgRoot = Join-Path $repository 'Build/vcpkg-release' }
$VcpkgRoot = (Resolve-Path -LiteralPath $VcpkgRoot).Path
if (-not (Test-Path -LiteralPath (Join-Path $VcpkgRoot 'vcpkg.exe') -PathType Leaf)) {
    throw '找不到 vcpkg.exe。请先用 Meta/ladybird.py vcpkg --preset Release 准备 vcpkg。'
}

# 继承上游依赖版本和覆盖规则，SDK 构建省去 Qt 界面和 ANGLE 合成依赖。
$manifest = Get-Content -Raw -LiteralPath (Join-Path $repository 'vcpkg.json') | ConvertFrom-Json -AsHashtable
$manifest.dependencies = @($manifest.dependencies | Where-Object {
    $port = if ($_ -is [string]) { $_ } else { $_.name }
    $port -ne 'angle' -and $port -notmatch '^qt'
})
New-Item -ItemType Directory -Force -Path $manifestDirectory | Out-Null
$manifest | ConvertTo-Json -Depth 32 | Set-Content -Encoding utf8NoBOM -LiteralPath (Join-Path $manifestDirectory 'vcpkg.json')

$previousVcpkgRoot = $env:VCPKG_ROOT
$previousVcpkgConcurrency = $env:VCPKG_MAX_CONCURRENCY
try {
    $env:VCPKG_ROOT = $VcpkgRoot
    $env:VCPKG_MAX_CONCURRENCY = $Parallel.ToString()
    & $cmakePath --preset Release -S $repository -B $build -DCMAKE_BUILD_TYPE=Release -DEMBEETLE_BUILD_SDK=ON `
        -DENABLE_GUI_TARGETS=OFF -DBUILD_TESTING=OFF -DLADYBIRD_ENABLE_UPDATE_CHECK=OFF `
        "-DCMAKE_MAKE_PROGRAM=$ninjaPath" "-DPKG_CONFIG_EXECUTABLE=$pkgConfigPath" `
        "-DVCPKG_MANIFEST_DIR=$manifestDirectory" "-DVCPKG_OVERLAY_PORTS=$overlays"
    if ($LASTEXITCODE -ne 0) { throw "Embeetle 配置失败，退出码 $LASTEXITCODE。" }

    & $cmakePath --build $build --target Embeetle --parallel $Parallel
    if ($LASTEXITCODE -ne 0) { throw "Embeetle 构建失败，退出码 $LASTEXITCODE。" }
    Get-Item -LiteralPath (Join-Path $build 'bin/Embeetle.dll')
}
finally {
    $env:VCPKG_ROOT = $previousVcpkgRoot
    $env:VCPKG_MAX_CONCURRENCY = $previousVcpkgConcurrency
}
