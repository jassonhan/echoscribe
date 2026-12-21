# EchoScribe 一键构建脚本
# 用法： powershell -ExecutionPolicy Bypass -File scripts\build.ps1
# 产物： build\publish\EchoScribe.exe + build\installer\EchoScribe-Setup-1.0.0.exe

param(
    [switch] $SkipInstaller,
    [switch] $SingleFile
)

$ErrorActionPreference = 'Continue'
$Root = Split-Path -Parent $PSScriptRoot
$SdkDir = Join-Path $Root 'tools\dotnet-sdk'
$Dotnet = Join-Path $SdkDir 'dotnet.exe'
$Project = Join-Path $Root 'src\EchoScribe\EchoScribe.csproj'
$PublishDir = Join-Path $Root 'build\publish'
$LogDir = Join-Path $Root 'build\logs'
$Iss = Join-Path $Root 'scripts\EchoScribe.iss'
$Iscc = Join-Path $Root 'tools\InnoSetup6\ISCC.exe'

New-Item -ItemType Directory -Force -Path $LogDir | Out-Null

# ---- 1. 准备便携 .NET SDK ----
if (-not (Test-Path $Dotnet)) {
    $zip = Join-Path $Root 'tools\dotnet-sdk-8.0.416.zip'
    if (-not (Test-Path $zip)) { throw "缺少 SDK 压缩包：$zip" }
    Write-Host '[1/4] 解压 .NET 8 SDK ...' -ForegroundColor Cyan
    Expand-Archive -Path $zip -DestinationPath $SdkDir -Force
}
if (-not (Test-Path $Dotnet)) { throw "未找到 dotnet.exe：$Dotnet" }

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:NUGET_XMLDOC_MODE = 'skip'

& $Dotnet --version

# ---- 2. 还原依赖 ----
Write-Host '[2/4] 还原 NuGet 依赖 ...' -ForegroundColor Cyan
& $Dotnet restore $Project --verbosity minimal 2>&1 | Tee-Object -FilePath (Join-Path $LogDir 'restore.log')
if ($LASTEXITCODE -ne 0) { throw "restore 失败，退出码 $LASTEXITCODE" }

# 项目版本（发布前就要知道，用于「出厂目录被占用」时的版本目录回退）
$projText = Get-Content $Project -Raw
$projVer = [regex]::Match($projText, '<Version>([0-9.]+)</Version>').Groups[1].Value
if (-not $projVer) { throw "无法从项目文件读取 <Version>" }

# ---- 3. 发布 self-contained ----
Write-Host '[3/4] 编译并发布 Release / win-x64 / self-contained ...' -ForegroundColor Cyan
# 出厂目录 build\publish 常被「用户正在运行的绿色版」锁住（EchoScribe.dll 被占用）。
# 这种情况下不打断用户进程，改发布到 build\publish-<版本>，并把该目录传给出厂打包脚本。
$PublishSrcForIss = '..\build\publish'
$lockProbe = Join-Path $PublishDir 'EchoScribe.dll'
if (Test-Path $lockProbe) {
    try { $fs = [IO.File]::Open($lockProbe, 'Open', 'ReadWrite', 'None'); $fs.Close() }
    catch {
        $PublishDir = Join-Path $Root ("build\publish-" + $projVer)
        $PublishSrcForIss = $PublishDir
        Write-Host "  出厂目录被占用，改发布到：$PublishDir" -ForegroundColor Yellow
    }
}
if (Test-Path $PublishDir) { Remove-Item -Path $PublishDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $PublishDir | Out-Null

$singleValue = if ($SingleFile) { 'true' } else { 'false' }
$publishArgs = @(
    'publish', $Project,
    '-c', 'Release',
    '-r', 'win-x64',
    '--self-contained', 'true',
    '-o', $PublishDir,
    "-p:PublishSingleFile=$singleValue",
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:DebugType=None',
    '-p:DebugSymbols=false',
    '--verbosity', 'minimal'
)
& $Dotnet @publishArgs 2>&1 | Tee-Object -FilePath (Join-Path $LogDir 'publish.log')
if ($LASTEXITCODE -ne 0) { throw "publish 失败，退出码 $LASTEXITCODE" }

# 回归题集随包分发：发版后先用 --asr-eval 跑一遍，看 CER 有没有退化
$evalSet = Join-Path $Root 'testdata\asr-eval'
if (Test-Path $evalSet) {
    $dst = Join-Path $PublishDir 'eval-set'
    New-Item -ItemType Directory -Force -Path $dst | Out-Null
    Copy-Item -Path (Join-Path $evalSet '*') -Destination $dst -Force
    Write-Host ('  已复制回归题集：' + (Get-ChildItem $dst -Filter *.wav).Count + ' 条') -ForegroundColor Green
}

$exe = Join-Path $PublishDir 'EchoScribe.exe'
if (-not (Test-Path $exe)) { throw "未生成 EXE：$exe" }
Write-Host "  EXE: $exe" -ForegroundColor Green

# ---- 3.5 防呆断言：产物版本 / 打包源必须与新版本一致 ----
# 1.3.10/1.3.11 事故复盘：发布到了 build\publish，但 .iss 仍打包 build\publish-1.3.9 快照，
# 安装包文件名是新版、内容却是 1.3.9。这里把两件事都钉死，任何一处不一致就终止构建。
$exeVer = (Get-Item $exe).VersionInfo.FileVersion
if ($exeVer -notlike "$projVer*") {
    throw "发布产物版本 $exeVer 与项目版本 $projVer 不一致（发布会话可能复用了旧的 build\publish）"
}
$issText = Get-Content $Iss -Raw
if ($issText -notmatch [regex]::Escape('Source: "{#PublishSrc}\*"')) {
    throw "安装脚本的打包源必须引用 {#PublishSrc} —— 会装出旧版本，已终止"
}
$issVer = [regex]::Match($issText, '#define\s+AppVer\s+"([0-9.]+)"').Groups[1].Value
if (-not $issVer) { throw "安装脚本里找不到 #define AppVer" }
if ($exeVer -notlike "$issVer*") {
    throw "安装脚本 AppVer=$issVer 与发布产物 $exeVer 不一致（改了版本号忘了同步 .iss？）"
}
Write-Host "  版本校验通过：项目 $projVer / 产物 $exeVer / 打包源 build\publish / iss $issVer" -ForegroundColor Green

# ---- 4. 打包安装包 ----
if (-not $SkipInstaller) {
    Write-Host '[4/4] 生成安装包 ...' -ForegroundColor Cyan
    if (-not (Test-Path $Iscc)) { throw "未找到 Inno Setup 编译器：$Iscc" }
    & $Iscc "/DPublishSrc=$PublishSrcForIss" $Iss 2>&1 | Tee-Object -FilePath (Join-Path $LogDir 'installer.log')
    if ($LASTEXITCODE -ne 0) { throw "安装包编译失败，退出码 $LASTEXITCODE" }
}

Write-Host ''
Write-Host '构建完成。' -ForegroundColor Green
Get-ChildItem -Path (Join-Path $Root 'build\installer') -Filter '*.exe' -ErrorAction SilentlyContinue |
    ForEach-Object { Write-Host ("  安装包: {0}  ({1:N1} MB)" -f $_.FullName, ($_.Length / 1MB)) -ForegroundColor Green }
