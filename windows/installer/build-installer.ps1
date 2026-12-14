param(
    [string]$Version = "1.2.0",
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'

$scriptDir = $PSScriptRoot
$repoRoot = Split-Path -Parent $scriptDir
$publishDir = Join-Path $scriptDir 'publish\win-x64'
$outputDir = Join-Path $scriptDir 'output'
$issPath = Join-Path $scriptDir 'GlintBox.iss'
$csprojPath = Join-Path $repoRoot 'src\GlintBox.App\GlintBox.App.csproj'
$remoteHostCsprojPath = Join-Path $repoRoot 'src\GlintBox.RemoteHost\GlintBox.RemoteHost.csproj'
$slnPath = Join-Path $repoRoot 'GlintBox.sln'

$running = Get-Process GlintBox -ErrorAction SilentlyContinue
if ($running) {
    Write-Error "检测到 GlintBox (PID: $($running.Id -join ', ')) 正在运行，请先退出 GlintBox 后再打包。"
    exit 1
}

if (-not $SkipTests) {
    Write-Host "[1/4] 运行单元测试 (Release)..." -ForegroundColor Cyan
    & dotnet test $slnPath -c Release
    if ($LASTEXITCODE -ne 0) {
        Write-Error "单元测试失败，已中止打包。"
        exit $LASTEXITCODE
    }
}
else {
    Write-Host "[1/4] 已跳过单元测试 (-SkipTests)。" -ForegroundColor Yellow
}

Write-Host "[2/4] 清理并发布自包含 win-x64 应用到 $publishDir..." -ForegroundColor Cyan
if (Test-Path $publishDir) {
    Remove-Item -Path $publishDir -Recurse -Force
}

& dotnet publish $csprojPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=false `
    -p:Version=$Version `
    -o $publishDir
if ($LASTEXITCODE -ne 0) {
    Write-Error "dotnet publish (GlintBox.App) 失败。"
    exit $LASTEXITCODE
}

Write-Host "[2.5/4] 发布 GlintBox.RemoteHost.exe 至同一目录..." -ForegroundColor Cyan
& dotnet publish $remoteHostCsprojPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=false `
    -p:Version=$Version `
    -o $publishDir
if ($LASTEXITCODE -ne 0) {
    Write-Error "dotnet publish (GlintBox.RemoteHost) 失败。"
    exit $LASTEXITCODE
}

$requiredFiles = @(
    (Join-Path $publishDir 'GlintBox.exe'),
    (Join-Path $publishDir 'GlintBox.RemoteHost.exe'),
    (Join-Path $publishDir 'core\sing-box.exe'),
    (Join-Path $publishDir 'rulesets\geosite-anthropic.srs')
)
foreach ($req in $requiredFiles) {
    if (-not (Test-Path $req)) {
        Write-Error "发布输出缺少必要文件: $req"
        exit 1
    }
}

Write-Host "[3/4] 查找 Inno Setup 编译器 (ISCC.exe)..." -ForegroundColor Cyan
$iscc = $null
$cmdIscc = Get-Command ISCC.exe -ErrorAction SilentlyContinue
if ($cmdIscc) {
    $iscc = $cmdIscc.Source
}
else {
    $candidates = @(
        'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
        'C:\Program Files\Inno Setup 6\ISCC.exe',
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
    )
    $iscc = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}

if (-not $iscc) {
    Write-Error "未找到 Inno Setup 6 (ISCC.exe)，请先运行: winget install --id JRSoftware.InnoSetup"
    exit 1
}
Write-Host "使用编译器: $iscc" -ForegroundColor DarkGray

Write-Host "[4/4] 编译 Windows 安装包..." -ForegroundColor Cyan
New-Item -ItemType Directory -Force -Path $outputDir | Out-Null
& $iscc "/DMyAppVersion=$Version" "/DPublishDir=$publishDir" $issPath
if ($LASTEXITCODE -ne 0) {
    Write-Error "Inno Setup 编译安装包失败。"
    exit $LASTEXITCODE
}

$setupExe = Join-Path $outputDir "GlintBox-Setup-$Version-win-x64.exe"
if (-not (Test-Path $setupExe)) {
    Write-Error "未生成预期安装包文件: $setupExe"
    exit 1
}

$fi = Get-Item $setupExe
$sizeMb = [Math]::Round($fi.Length / 1MB, 2)
$sha256 = (Get-FileHash -Path $setupExe -Algorithm SHA256).Hash
$checksumFile = Join-Path $outputDir 'SHA256SUMS.txt'
[System.IO.File]::WriteAllText($checksumFile, "$sha256  $($fi.Name)`n", (New-Object System.Text.UTF8Encoding($false)))

Write-Host ""
Write-Host "打包完成！" -ForegroundColor Green
Write-Host "安装包路径: $setupExe"
Write-Host "校验文件  : $checksumFile"
Write-Host "文件大小  : $sizeMb MB ($($fi.Length) bytes)"
Write-Host "SHA256    : $sha256"
