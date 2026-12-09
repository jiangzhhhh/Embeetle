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
    throw '找不到 vcpkg.exe。请先 bootstrap vcpkg，或通过 -VcpkgRoot 指定位置。'
}

# 继承上游锁定版本，宿主绘制的 SDK 不构建浏览器合成器，字体通过宿主 API 提供。
$manifest = Get-Content -Raw -LiteralPath (Join-Path $repository 'vcpkg.json') | ConvertFrom-Json -AsHashtable
$manifest.dependencies = @($manifest.dependencies | Where-Object {
    $port = if ($_ -is [string]) { $_ } else { $_.name }
    $port -notin 'angle', 'skia' -and $port -notmatch '^qt'
})
foreach ($dependency in $manifest.dependencies) {
    if ($dependency -is [System.Collections.IDictionary] -and $dependency.name -eq 'harfbuzz') {
        $dependency['default-features'] = $false
        $dependency.features = @($dependency.features | Where-Object { $_ -ne 'freetype' })
    }
}
New-Item -ItemType Directory -Force -Path $manifestDirectory | Out-Null
$manifest | ConvertTo-Json -Depth 32 | Set-Content -Encoding utf8NoBOM -LiteralPath (Join-Path $manifestDirectory 'vcpkg.json')

$previousVcpkgRoot = $env:VCPKG_ROOT
$previousVcpkgConcurrency = $env:VCPKG_MAX_CONCURRENCY
try {
    $env:VCPKG_ROOT = $VcpkgRoot
    $env:VCPKG_MAX_CONCURRENCY = $Parallel.ToString()
    & $cmakePath --preset Release -S $repository -B $build -DCMAKE_BUILD_TYPE=Release -DEMBEETLE_BUILD_SDK=ON `
        -DENABLE_GUI_TARGETS=OFF -DBUILD_TESTING=OFF -DLADYBIRD_ENABLE_UPDATE_CHECK=OFF `
        -DCMAKE_INSTALL_BINDIR=sdk `
        "-DCMAKE_MAKE_PROGRAM=$ninjaPath" "-DPKG_CONFIG_EXECUTABLE=$pkgConfigPath" `
        "-DVCPKG_MANIFEST_DIR=$manifestDirectory" "-DVCPKG_OVERLAY_PORTS=$overlays"
    if ($LASTEXITCODE -ne 0) { throw "Embeetle 配置失败，退出码 $LASTEXITCODE。" }

    & $cmakePath --build $build --target Embeetle --parallel $Parallel
    if ($LASTEXITCODE -ne 0) { throw "Embeetle 构建失败，退出码 $LASTEXITCODE。" }
    foreach ($name in 'lagom-ipc.dll', 'lagom-imagedecoderclient.dll', 'lagom-camera.dll', 'lagom-platformfeatures.dll', 'freetype.dll', 'bz2.dll', 'libpng16.dll', 'EmbeetleWorker.exe', 'ladybird-net.exe') {
        $obsolete = Join-Path $build "sdk/$name"
        if (Test-Path -LiteralPath $obsolete -PathType Leaf) {
            Remove-Item -LiteralPath $obsolete
        }
    }
    Get-Item -LiteralPath (Join-Path $build 'sdk/Embeetle.dll')
}
finally {
    $env:VCPKG_ROOT = $previousVcpkgRoot
    $env:VCPKG_MAX_CONCURRENCY = $previousVcpkgConcurrency
}
