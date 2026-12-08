
WindowsCleaner build gate: restore -> build -> run tests -> print a summary.
Usage:
  powershell -ExecutionPolicy Bypass -File .\build.ps1
  powershell -ExecutionPolicy Bypass -File .\build.ps1 -Configuration Release
  powershell -ExecutionPolicy Bypass -File .\build.ps1 -SkipTests
#>
param(
    [string]$Configuration = "Debug",
    [switch]$SkipTests,
    [switch]$Package,
    [switch]$SingleFile,
    [switch]$FrameworkDependent,
    [switch]$Bootstrap,
    [switch]$Setup
)

# ---------------------------------------------------------------------------
# 防炸闸（2026-10-29 加）：那天 9 分钟里冒出 1521 个 powershell.exe，命令行全是
# `-ExecutionPolicy Bypass -File .\build.ps1`，机器几乎没法用。闸门两道：
#   ① 递归深度：脚本自己套自己最多 3 层，第 4 层直接退出（exit 2）；
#   ② 全局单实例：同一时刻只允许一个 build.ps1 在跑（exit 3）。
# 撞闸一律"秒退"——不排队、不重试、不派生子进程。所以即使外面的调用方又写成
# 循环，结果也只是每个进程启动即退出，不会再攒出一千个进程。
# 这两道闸都只在本进程内生效，正常单跑一次 `.\build.ps1 -Setup` 完全不受影响。
# ---------------------------------------------------------------------------
$__depth = 0
$__depthRaw = [Environment]::GetEnvironmentVariable("WINDOWSCLEANER_BUILD_DEPTH")
if ($__depthRaw) { [void][int]::TryParse($__depthRaw, [ref]$__depth) }
if ($__depth -ge 3) {
    Write-Host ("build.ps1 已经嵌套 " + $__depth + " 层，拒绝继续往下套（防止进程风暴）。") -ForegroundColor Yellow
    exit 2
}
[Environment]::SetEnvironmentVariable("WINDOWSCLEANER_BUILD_DEPTH", [string]($__depth + 1), "Process")

$__mutex = $null
$__locked = $true
try {
    $__mutex = New-Object System.Threading.Mutex -ArgumentList @($false, "Local\WindowsCleaner-build-ps1")
    try { $__locked = $__mutex.WaitOne(0) }
    catch [System.Threading.AbandonedMutexException] { $__locked = $true }
} catch {
    # 拿不到互斥体（权限等异常）时放行，别把正常构建挡死
    $__locked = $true
}
if (-not $__locked) {
    Write-Host "已经有一个 build.ps1 在跑（同一时刻只允许一个），这次直接退出。" -ForegroundColor Yellow
    exit 3
}

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

function Step($text) {
    Write-Host ""
    Write-Host ("=== " + $text + " ===") -ForegroundColor Cyan
}

$sw = [Diagnostics.Stopwatch]::StartNew()

Step "restore + build ($Configuration)"
& dotnet build "WindowsCleaner.sln" -c $Configuration --nologo -v q
if ($LASTEXITCODE -ne 0) {
    Write-Host "BUILD FAILED" -ForegroundColor Red
    exit 1
}

$outDir = Join-Path $root ("bin\" + $Configuration)
Step "artifacts"
Get-ChildItem $outDir -Filter "WindowsCleaner*.exe" | ForEach-Object {
    Write-Host ("  " + $_.Name + "  " + $_.Length + " bytes")
}

if (-not $SkipTests) {
    Step "unit tests"
    # 注意：不要直接跑 WindowsCleaner.Tests.exe。build 输出目录里同时存在 hostfxr.dll /
    # hostpolicy.dll（它们是 RID 相关的原生资产），apphost 会把自己当成「自包含」，
    # 于是只在这个目录里找 framework，报 "You must install or update .NET"。
    # 用 dotnet host 直接跑托管 dll 才是稳定的做法（发布出来的单文件不受影响，
    # 因为 bundle 里没有这两个 dll）。
    $testDll = Join-Path $outDir "WindowsCleaner.Tests.dll"
    if (-not (Test-Path $testDll)) {
        Write-Host "test dll not found: $testDll" -ForegroundColor Red
        exit 1
    }
    & dotnet exec $testDll
    if ($LASTEXITCODE -ne 0) {
        Write-Host "TESTS FAILED" -ForegroundColor Red
        exit 1
    }
}

if ($Package) {
    Step "package"
    $stamp = Get-Date -Format "yyyyMMdd-HHmmss"
    $pkgRoot = Join-Path $root ("dist\WindowsCleaner-" + $stamp)
    New-Item -ItemType Directory -Force -Path $pkgRoot | Out-Null
    foreach ($name in @("WindowsCleaner.exe", "WindowsCleanerWorker.exe", "WindowsCleanerElevator.exe")) {
        Copy-Item (Join-Path $outDir $name) $pkgRoot -Force
    }
    Get-ChildItem $outDir -Filter "*.dll" | Where-Object { $_.Name -like "WindowsCleaner.*" -or $_.Name -like "System.Management*" } |
        ForEach-Object { Copy-Item $_.FullName $pkgRoot -Force }
    Get-ChildItem $outDir -Filter "*.json" | ForEach-Object { Copy-Item $_.FullName $pkgRoot -Force }
    Copy-Item (Join-Path $root "README.md") $pkgRoot -Force
    Write-Host ("  packaged to " + $pkgRoot)
}

if ($SingleFile) {
    # 默认「自包含单文件」：把 .NET 运行时一起打进去，全新电脑（没装任何运行时）双击即用。
    # 代价是它要先把原生库解包到 %TEMP%\.net\ 才能启动——%TEMP% 不可写的环境会失败，
    # 那种环境请加 -FrameworkDependent（原生库来自系统运行时，不需要解包）。
    $selfContained = -not [bool]$FrameworkDependent
    if ($selfContained) {
        Step "single-file publish (self-contained portable, win-x64)"
    } else {
        Step "single-file publish (framework-dependent, win-x64)"
    }
    $publishDir = Join-Path $root $(if ($selfContained) { "dist\single" } else { "dist\single-lite" })
    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }

    $nativeExtract = if ($selfContained) { "true" } else { "false" }
    & dotnet publish (Join-Path $root "src\WindowsCleaner.UI\WindowsCleaner.UI.csproj") `
        -c Release -r win-x64 --self-contained $(if ($selfContained) { "true" } else { "false" }) `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=$nativeExtract `
        -p:EnableCompressionInSingleFile=$(if ($selfContained) { "true" } else { "false" }) `
        -p:DebugType=None -p:DebugSymbols=false `
        -p:GenerateDocumentationFile=false `
        -o $publishDir --nologo -v q
    if ($LASTEXITCODE -ne 0) {
        Write-Host "PUBLISH FAILED" -ForegroundColor Red
        exit 1
    }

    # 只留一个可执行文件：三进程靠「同一个 exe + 角色参数」拉起自己，
    # 目录里多出来的 apphost / pdb 会让「单文件」变成假单文件。
    foreach ($item in Get-ChildItem $publishDir) {
        if ($item.Name -ieq "WindowsCleaner.exe") { continue }
        Remove-Item $item.FullName -Recurse -Force
    }
    $single = Join-Path $publishDir "WindowsCleaner.exe"
    Move-Item (Join-Path $publishDir "WindowsCleaner.exe") $single -Force
    $size = (Get-Item $single).Length
    Write-Host ("  " + $single)
    Write-Host ("  " + [Math]::Round($size / 1MB, 1) + " MB  " + $(if ($selfContained) { "单文件｜自带运行时，全新电脑双击即用" } else { "单文件｜轻量版，需要 .NET 8 桌面运行时" }))
}

if ($Bootstrap) {
    # 出厂交付物：约 1.5 MB 的启动器（net48，任何 Windows 10/11 都能双击）。
    # 它内嵌「框架依赖单文件」的应用载荷，启动时解包到 %LOCALAPPDATA%（一定可写）。
    # 所以既不需要预装 .NET 8（缺了会弹窗给微软官方下载链接），也不会踩 %TEMP% 不可写的坑
    # —— 这正是 63 MB 自包含单文件「打不开」的根因。
    Step "bootstrap build (launcher + embedded app payload)"
    $staging = Join-Path $root "dist\_staging"
    if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }

    & dotnet publish (Join-Path $root "src\WindowsCleaner.UI\WindowsCleaner.UI.csproj") `
        -c Release -r win-x64 --self-contained false `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=false `
        -p:EnableCompressionInSingleFile=false `
        -p:DebugType=None -p:DebugSymbols=false `
        -o $staging --nologo -v q
    if ($LASTEXITCODE -ne 0) { Write-Host "PAYLOAD PUBLISH FAILED" -ForegroundColor Red; exit 1 }

    $appExe = Join-Path $staging "WindowsCleaner.exe"
    if (-not (Test-Path $appExe)) { Write-Host "payload not found: $appExe" -ForegroundColor Red; exit 1 }
    $payload = Join-Path $staging "WindowsCleaner.App.exe"
    Move-Item $appExe $payload -Force

    $bootOut = Join-Path $root "dist\_boot"
    if (Test-Path $bootOut) { Remove-Item $bootOut -Recurse -Force }
    & dotnet build (Join-Path $root "src\WindowsCleaner.Bootstrapper\WindowsCleaner.Bootstrapper.csproj") `
        -c Release -p:PayloadFile="$payload" -o $bootOut --nologo -v q
    if ($LASTEXITCODE -ne 0) { Write-Host "BOOTSTRAP BUILD FAILED" -ForegroundColor Red; exit 1 }

    $final = Join-Path $root "dist\WindowsCleaner.exe"
    Copy-Item (Join-Path $bootOut "WindowsCleaner.exe") $final -Force
    Remove-Item $staging, $bootOut -Recurse -Force

    $mb = [Math]::Round((Get-Item $final).Length / 1MB, 2)
    Write-Host ("  " + $final)
    Write-Host ("  " + $mb + " MB  启动器｜任何 Windows 10/11 双击即用；缺 .NET 8 会弹窗给官方下载链接")
}
if ($Setup) {
    # 出厂安装包：启动器（1.x MB，任何 Win10/11 双击即用）+ 安装程序（解压、快捷方式、卸载项）。
    # 产物：
    #   dist\WindowsCleaner-Setup-<版本>.exe   安装程序
    #   dist\WindowsCleaner-<版本>-win64.zip   解压即用包（启动器 + 使用说明）
    Step "setup build (launcher + installer + portable zip)"

    $props = Get-Content (Join-Path $root "Directory.Build.props") -Raw
    $verMatch = [regex]::Match($props, '<Version>([^<]+)</Version>')
    $version = if ($verMatch.Success) { $verMatch.Groups[1].Value } else { "0.0.0" }
    Write-Host ("  version " + $version)

    $staging = Join-Path $root "dist\_setup_staging"
    $bootOut = Join-Path $root "dist\_setup_boot"
    $payloadDir = Join-Path $root "dist\_setup_payload"
    foreach ($d in @($staging, $bootOut, $payloadDir)) {
        if (Test-Path $d) { Remove-Item $d -Recurse -Force }
        New-Item -ItemType Directory -Force -Path $d | Out-Null
    }

    # 1) 应用载荷：框架依赖单文件（不要自包含——它要解包原生库到 %TEMP%，那是最常见的「打不开」原因）
    & dotnet publish (Join-Path $root "src\WindowsCleaner.UI\WindowsCleaner.UI.csproj") `
        -c Release -r win-x64 --self-contained false `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=false `
        -p:EnableCompressionInSingleFile=false `
        -p:DebugType=None -p:DebugSymbols=false `
        -o $staging --nologo -v q
    if ($LASTEXITCODE -ne 0) { Write-Host "PAYLOAD PUBLISH FAILED" -ForegroundColor Red; exit 1 }

    $appExe = Join-Path $staging "WindowsCleaner.exe"
    if (-not (Test-Path $appExe)) { Write-Host "payload not found: $appExe" -ForegroundColor Red; exit 1 }
    $appPayload = Join-Path $staging "WindowsCleaner.App.exe"
    Move-Item $appExe $appPayload -Force
    # single-file 目录里只留应用本体，别把 pdb / apphost 混进载荷
    Get-ChildItem $staging | Where-Object { $_.Name -ine "WindowsCleaner.App.exe" } | Remove-Item -Recurse -Force

    # 2) 启动器（net48，内嵌上面的应用）
    & dotnet build (Join-Path $root "src\WindowsCleaner.Bootstrapper\WindowsCleaner.Bootstrapper.csproj") `
        -c Release -p:PayloadFile="$appPayload" -o $bootOut --nologo -v q
    if ($LASTEXITCODE -ne 0) { Write-Host "BOOTSTRAP BUILD FAILED" -ForegroundColor Red; exit 1 }
    $launcher = Join-Path $bootOut "WindowsCleaner.exe"
    if (-not (Test-Path $launcher)) { Write-Host "launcher not found: $launcher" -ForegroundColor Red; exit 1 }

    # 3) 便携包：启动器 + 使用说明
    $readme = Join-Path $root "docs\使用说明.txt"
    $portableDir = Join-Path $root "dist\_setup_portable"
    if (Test-Path $portableDir) { Remove-Item $portableDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $portableDir | Out-Null
    Copy-Item $launcher (Join-Path $portableDir "WindowsCleaner.exe") -Force
    if (Test-Path $readme) { Copy-Item $readme $portableDir -Force }
    $zipPath = Join-Path $root ("dist\WindowsCleaner-" + $version + "-win64.zip")
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Compress-Archive -Path (Join-Path $portableDir "*") -DestinationPath $zipPath -CompressionLevel Optimal
    Write-Host ("  " + $zipPath + "  " + [Math]::Round((Get-Item $zipPath).Length / 1KB, 1) + " KB")

    # 4) 安装程序的载荷：与便携包同一份内容
    Copy-Item $launcher (Join-Path $payloadDir "WindowsCleaner.exe") -Force
    if (Test-Path $readme) { Copy-Item $readme $payloadDir -Force }
    # 目标 zip 放在 payloadDir 外面：放里面会把正在写入的 zip 自己压进去
    $payloadZipFinal = Join-Path $root "dist\_setup_payload.zip"
    if (Test-Path $payloadZipFinal) { Remove-Item $payloadZipFinal -Force }
    Compress-Archive -Path (Join-Path $payloadDir "*") -DestinationPath $payloadZipFinal -CompressionLevel Optimal

    # 5) 安装程序
    $setupOut = Join-Path $root "dist\_setup_out"
    if (Test-Path $setupOut) { Remove-Item $setupOut -Recurse -Force }

    # 安装程序用「自包含单文件」发布：目标机不需要装 .NET 8，双击就能装。
    # 不要用框架依赖再打成多文件——目标机没有运行时的时候 apphost 连 Main 都进不去
    # （现象是双击没反应 / 事件日志只有 0xE0434352）。
    & dotnet publish (Join-Path $root "src\WindowsCleaner.Setup\WindowsCleaner.Setup.csproj") `
        -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=None -p:DebugSymbols=false `
        -p:PayloadFile="$payloadZipFinal" `
        -o $setupOut --nologo -v q
    if ($LASTEXITCODE -ne 0) { Write-Host "SETUP BUILD FAILED" -ForegroundColor Red; exit 1 }

    $setupFinal = Join-Path $root ("dist\WindowsCleaner-Setup-" + $version + ".exe")
    Copy-Item (Join-Path $setupOut "WindowsCleanerSetup.exe") $setupFinal -Force
    Write-Host ("  " + $setupFinal + "  " + [Math]::Round((Get-Item $setupFinal).Length / 1MB, 2) + " MB")

    foreach ($d in @($staging, $bootOut, $payloadDir, $payloadZipFinal, $portableDir, $setupOut)) {
        if (Test-Path $d) { Remove-Item $d -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

$sw.Stop()
Write-Host ""
Write-Host ("ALL GREEN in " + [int]$sw.Elapsed.TotalSeconds + "s") -ForegroundColor Green
