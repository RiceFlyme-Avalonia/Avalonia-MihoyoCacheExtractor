<#
.SYNOPSIS
    米游启动视图提取（Avalonia 12）一键 Debug / 发布 / 压缩 / 复制exe。

.DESCRIPTION
    -Debug    清理 bin\Debug 后干净重建（默认不启动）。
    -Publish  Release 自包含单文件（IL 裁剪）发布到桌面【米哈游缓存提取】，
              config.json 随 exe 放在同目录（不打入单文件包，便于持久改写），剔除 pdb；
              桌面目录可能含“视频/图片”用户输出，发布只覆盖程序文件，绝不整目录删除。
    -Compress 把桌面发布目录中的程序（exe+config.json）用 7z 极限压缩为桌面【米哈游缓存提取_v<版本>.7z】，
              归档内保留同名顶层文件夹；同名历史包自动加时间戳，绝不覆盖（备份保留）。
              压缩校验通过后，把 exe 镜像同步到套装目录【其它套装\米游启动视图提取】，
              套装缺少 config.json 时写入通用脱敏配置（路径留空，运行时自动定位/回退桌面）。
    -CopyExe  仅把桌面发布目录里的 exe 覆盖到套装目录（不压缩、不同步其他文件）；
              若 exe 正在运行导致占用，请先关闭程序或加 -Kill 后重试。

    默认不结束残留进程、不做启动冒烟（遵循工程偏好）；需要时用 -Kill / -Smoke。
    本工具零 PowerShell 依赖，不携带 pwsh 运行时；套装复用根目录共享 pwsh-min（本工具实际不需要）。

.PARAMETER Version
    可选版本号（示例 1.6.0 或 v1.6.0），搭配 -Debug / -Publish 回写 csproj 的
    <Version> 与 <FileVersion>。不传则保持现有版本号。

.PARAMETER Runtime
    发布目标运行时标识，默认 win-x64。

.PARAMETER NoTrim
    关闭 IL 裁剪（默认开启；真机发现类型被误删时用此参数回退完整运行时）。

.PARAMETER Kill
    发布/重建前结束同名残留进程（默认不结束）。

.PARAMETER Smoke
    发布后启动 exe 做存活判定（默认不冒烟）。
#>

param(
    [switch]$Debug,
    [switch]$Publish,
    [switch]$Compress,
    [string]$Version,
    [string]$Runtime = 'win-x64',
    [switch]$NoTrim,
    [switch]$Kill,
    [switch]$Smoke,
    [switch]$CopyExe
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch {}
$OutputEncoding = [System.Text.Encoding]::UTF8

# ---------- 路径常量 ----------
$SdkRoot    = 'D:\SoftwareDir\补丁驱动\DotnetSDK'
$ProjectDir = 'D:\ToolBox\米游启动视图提取'
$Csproj     = Join-Path $ProjectDir 'MihoyoCacheExtractor.csproj'
$Desktop    = [Environment]::GetFolderPath('Desktop')
# 桌面发布目录/压缩包名（用户指定）；套装同步目录名与工具箱 apps.json 保持一致。
$DesktopName = '米哈游缓存提取'
$PackName    = '米游启动视图提取'
$PublishDir = Join-Path $Desktop $DesktopName
$PublishExe = 'MihoyoCacheExtractor.exe'
$DebugExe   = Join-Path $ProjectDir 'bin\Debug\net10.0-windows\MihoyoCacheExtractor.exe'
$DebugDir   = Join-Path $ProjectDir 'bin\Debug'
$PublishLog = Join-Path $env:TEMP 'mhy_extractor_publish.log'
$ProcessNames = @('MihoyoCacheExtractor')

# 随包配置（csproj 已设 ExcludeFromSingleFile，发布时会复制到 exe 旁；此处仅兜底）
$ConfigName = 'config.json'
$DefaultConfig = Join-Path $ProjectDir $ConfigName

# ---------- 套装同步（套装根\PackName，仅镜像 exe，不清空目录） ----------
$PackDir   = 'D:\SoftwareDir\其它套装'
$TargetDir = Join-Path $PackDir $PackName

# 套装/通用分发用脱敏配置：缓存与输出路径留空，程序运行时自动搜索当前用户缓存、输出回退桌面。
$BundleConfigJson = @'
{
  "CachePath": "",
  "AutoKillLauncher": true,
  "DownloadVideos": true,
  "ExportImages": true,
  "AssembleFromCache": true,
  "OutputDir": "",
  "DownloadTimeoutSec": 300
}
'@

$SevenZip = 'C:\Program Files\7-Zip\7z.exe'

# ---------- 环境：定位 dotnet ----------
$env:DOTNET_ROOT = $SdkRoot
$env:PATH = "$SdkRoot;$env:PATH"
try { $env:DOTNET_CLI_UI_LANGUAGE = 'zh-Hans' } catch {}

function Write-Step([string]$msg) { Write-Host "`n==> $msg" -ForegroundColor Cyan }

function Stop-StaleProcesses {
    foreach ($name in $ProcessNames) {
        Get-Process -Name $name -ErrorAction SilentlyContinue |
            Stop-Process -Force -ErrorAction SilentlyContinue
    }
}

function Get-CsprojVersion {
    $text = [IO.File]::ReadAllText($Csproj, [Text.Encoding]::UTF8)
    $m = [Text.RegularExpressions.Regex]::Match($text, '<Version>([^<]+)</Version>')
    if ($m.Success) { return $m.Groups[1].Value.Trim() }
    return '1.0.0'
}

# 确保发布目录带默认 config.json：已存在则保留（用户可能改过），缺失才从工程根复制。
function Ensure-DefaultConfig {
    param([string]$Dir)
    if (-not (Test-Path -LiteralPath $Dir)) { return }
    $dst = Join-Path $Dir $ConfigName
    if (Test-Path -LiteralPath $dst) { return }
    if (Test-Path -LiteralPath $DefaultConfig) {
        Copy-Item -LiteralPath $DefaultConfig -Destination $dst -Force
        Write-Host "  ✓ 已带入默认配置: $ConfigName" -ForegroundColor DarkGray
    }
}

# 套装目录配置：缺失时写入通用脱敏版（不复制本机真实路径配置）；已存在则保留用户修改。
function Ensure-BundleConfig {
    param([string]$Dir)
    if (-not (Test-Path -LiteralPath $Dir)) { New-Item -ItemType Directory -Path $Dir -Force | Out-Null }
    $dst = Join-Path $Dir $ConfigName
    if (Test-Path -LiteralPath $dst) { return }
    [IO.File]::WriteAllText($dst, $BundleConfigJson, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "  ✓ 已写入通用配置（路径留空，运行时自动定位）: $ConfigName" -ForegroundColor DarkGray
}

# 仅把发布目录的 exe 镜像到套装目录（robocopy 单文件，不清空、不删除套装其他文件）。
function Sync-ExeToBundle {
    if (-not (Test-Path -LiteralPath $TargetDir)) { New-Item -ItemType Directory -Path $TargetDir -Force | Out-Null }
    $srcExe = Join-Path $PublishDir $PublishExe
    if (-not (Test-Path -LiteralPath $srcExe)) { throw "桌面发布目录缺少 exe：$srcExe，请先执行 -Publish" }
    Write-Step "同步 exe 到套装：$TargetDir"
    & C:\Windows\System32\robocopy.exe "$PublishDir" "$TargetDir" "$PublishExe" /NFL /NDL /NJH /NJS | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy 同步 exe 失败，退出码 $LASTEXITCODE（若 exe 正在运行，请关闭后重试或加 -Kill）" }
    Ensure-BundleConfig $TargetDir
    $dstExe = Join-Path $TargetDir $PublishExe
    $size = (Get-Item -LiteralPath $dstExe).Length / 1MB
    Write-Host ("  ✓ 套装 exe：{0}（{1:N2} MB）" -f $dstExe, $size) -ForegroundColor Green
}

# 版本号同步：同时回写 <Version> 与 <FileVersion>（FileVersion 需四段数字）。
function Set-AppVersion {
    param([string]$Raw)
    $v = ($Raw.Trim() -replace '^[vV]', '')
    if ($v -notmatch '^\d+(\.\d+){1,3}$') {
        throw "版本号格式无效：$Raw（示例：1.6.0 或 v1.6.0）"
    }
    $fileVer = if (($v -split '\.').Count -eq 3) { "$v.0" } else { $v }

    $utf8 = New-Object System.Text.UTF8Encoding($false)
    $projText = [IO.File]::ReadAllText($Csproj, [Text.Encoding]::UTF8)
    $projText = [Text.RegularExpressions.Regex]::Replace(
        $projText, '<Version>[^<]*</Version>', "<Version>$v</Version>")
    $projText = [Text.RegularExpressions.Regex]::Replace(
        $projText, '<FileVersion>[^<]*</FileVersion>', "<FileVersion>$fileVer</FileVersion>")
    [IO.File]::WriteAllText($Csproj, $projText, $utf8)

    Write-Host "版本号已同步：v$v（文件版本 $fileVer）" -ForegroundColor DarkCyan
}

$doKill = $Kill.IsPresent
$doSmoke = $Smoke.IsPresent

# ===== 无参数：用法 =====
if (-not $Debug -and -not $Publish -and -not $Compress -and -not $CopyExe) {
    Write-Host '用法：' -ForegroundColor Yellow
    Write-Host '  pwsh .\发布.ps1 -Debug      # Debug 干净重建'
    Write-Host '  pwsh .\发布.ps1 -Publish    # Release 自包含单文件发布到桌面'
    Write-Host '  pwsh .\发布.ps1 -Compress   # 桌面发布目录极限压缩为带版本号 7z，并镜像 exe 到套装'
    Write-Host '  pwsh .\发布.ps1 -CopyExe    # 仅覆盖套装目录 exe（不压缩）'
    Write-Host '  版本号：搭配 -Debug/-Publish 加 -Version 2.0.0（或 v2.0.0）' -ForegroundColor DarkGray
    Write-Host '  可选：-Runtime win-x86|win-arm64  -NoTrim  -Kill  -Smoke' -ForegroundColor DarkGray
    exit 0
}

# ===== -Debug 快速测试 =====
if ($Debug) {
    if ($Version) { Set-AppVersion -Raw $Version }
    if ($doKill) { Stop-StaleProcesses }

    Write-Step '清理 Debug 输出文件夹'
    if (Test-Path -LiteralPath $DebugDir) {
        Remove-Item -LiteralPath $DebugDir -Recurse -Force
    }

    Write-Step '编译 Debug（干净重建）'
    & dotnet build $Csproj -c Debug --no-incremental --nologo -v minimal
    if ($LASTEXITCODE -ne 0) { throw "dotnet build 退出码 $LASTEXITCODE" }

    if (-not (Test-Path -LiteralPath $DebugExe)) { throw "找不到 Debug exe：$DebugExe" }
    Write-Host 'Debug 构建完成。' -ForegroundColor Green

    if ($doSmoke) { Start-Process -FilePath $DebugExe }
    exit 0
}

# ===== -Publish 发布 =====
if ($Publish) {
    if ($Version) { Set-AppVersion -Raw $Version }
    if ($doKill) { Stop-StaleProcesses }

    # 桌面发布目录可能同时是程序输出目录（含“视频”“图片”等用户提取成果），严禁整目录递归删除；
    # 仅确保目录存在，dotnet publish 覆盖同名程序文件，用户数据原样保留。
    New-Item -ItemType Directory -Path $PublishDir -Force | Out-Null
    Ensure-DefaultConfig $PublishDir

    $publishArgs = @(
        'publish', $Csproj,
        '-c', 'Release',
        '-r', $Runtime,
        '-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',
        '-p:EnableCompressionInSingleFile=true',
        '-p:DebugSymbols=false',
        '-p:DebugType=none',
        '--self-contained', 'true',
        '-o', $PublishDir
    )
    if (-not $NoTrim) { $publishArgs += '-p:PublishTrimmed=true' }

    Write-Step ("Release 单文件发布（IL 裁剪：" + (-not $NoTrim) + "）")
    & dotnet @publishArgs > $PublishLog 2>&1
    $code = $LASTEXITCODE

    $errors = Select-String -Path $PublishLog -Pattern 'error CS|error IL|AVLN' -ErrorAction SilentlyContinue
    if ($errors) {
        Write-Host "`n发布错误：" -ForegroundColor Red
        $errors | ForEach-Object { Write-Host $_.Line -ForegroundColor Red }
        exit 1
    }
    if ($code -ne 0) {
        Write-Host "`ndotnet publish 退出码 $code" -ForegroundColor Red
        Get-Content $PublishLog -Tail 20
        exit 1
    }

    $exe = Join-Path $PublishDir $PublishExe
    if (-not (Test-Path -LiteralPath $exe)) {
        Write-Host "`n缺少发布 exe：$exe" -ForegroundColor Red
        exit 1
    }

    # 剔除 pdb（带重试）
    for ($a = 1; $a -le 3; $a++) {
        $pdbFiles = Get-ChildItem -LiteralPath $PublishDir -Recurse -Filter '*.pdb' -ErrorAction SilentlyContinue
        if (-not $pdbFiles) { break }
        foreach ($f in $pdbFiles) {
            try { Remove-Item -LiteralPath $f.FullName -Force -ErrorAction Stop } catch {}
        }
        Start-Sleep -Milliseconds 400
    }

    Ensure-DefaultConfig $PublishDir

    $exeSize = (Get-Item -LiteralPath $exe).Length / 1MB
    $dirSize = ((Get-ChildItem -LiteralPath $PublishDir -Recurse -File |
        Measure-Object -Property Length -Sum).Sum) / 1MB
    Write-Host ("`nexe 体积：{0:N2} MB    发布目录合计：{1:N2} MB" -f $exeSize, $dirSize) -ForegroundColor Green
    Write-Host "发布目录：$PublishDir" -ForegroundColor Cyan

    if ($doSmoke) {
        Write-Step '启动冒烟判定（3 秒）'
        $proc = Start-Process -FilePath $exe -WorkingDirectory $PublishDir -PassThru
        Start-Sleep -Seconds 3
        $alive = Get-Process -Id $proc.Id -ErrorAction SilentlyContinue
        if ($alive) {
            Write-Host "进程存活：PID $($proc.Id)。" -ForegroundColor Green
        }
        else {
            Write-Host '进程未存活（启动即退出或崩溃）。' -ForegroundColor Red
            exit 2
        }
    }

    Write-Host "`n发布完成。" -ForegroundColor Green
    exit 0
}

# ===== -Compress 极限压缩 =====
if ($Compress) {
    if ($doKill) { Stop-StaleProcesses }

    $srcDir = $PublishDir
    if (-not (Test-Path -LiteralPath $srcDir)) {
        throw "桌面发布目录不存在：$srcDir，请先执行 -Publish"
    }
    if (-not (Test-Path -LiteralPath $SevenZip)) {
        throw "找不到 7-Zip：$SevenZip"
    }

    Ensure-DefaultConfig $srcDir
    Get-ChildItem -LiteralPath $srcDir -Recurse -Filter '*.pdb' -ErrorAction SilentlyContinue |
        Remove-Item -Force -ErrorAction SilentlyContinue

    $ver = Get-CsprojVersion
    $packFile = Join-Path $Desktop "$DesktopName`_v$ver.7z"
    # 历史版本包保留：同名已存在时追加时间戳，绝不覆盖。
    if (Test-Path -LiteralPath $packFile) {
        $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
        $packFile = Join-Path $Desktop "$DesktopName`_v$ver`_$stamp.7z"
        Write-Host "同名包已存在，改用时间戳文件名：$(Split-Path -Leaf $packFile)" -ForegroundColor DarkYellow
    }

    # 桌面发布目录可能混入“视频/图片”等用户输出，不能整体压缩。
    # 先在临时目录组装只含程序（exe + config.json）的干净文件夹，归档内保留同名顶层目录。
    $stageRoot = Join-Path $env:TEMP ("mhy_pkg_" + [guid]::NewGuid().ToString('N'))
    $stageDir  = Join-Path $stageRoot $DesktopName
    New-Item -ItemType Directory -Path $stageDir -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $srcDir $PublishExe) -Destination $stageDir -Force
    $cfgSrc = Join-Path $srcDir $ConfigName
    if (Test-Path -LiteralPath $cfgSrc) { Copy-Item -LiteralPath $cfgSrc -Destination $stageDir -Force }

    Write-Step "7z 极限压缩（仅程序文件）-> $packFile"
    Push-Location $stageRoot
    try {
        & $SevenZip a -t7z -sccUTF-8 $packFile "$DesktopName" -mx=9 -m0=lzma2 -mfb=273 -ms=on -mmt=on -myx=9 '-xr!*.pdb' -y
        if ($LASTEXITCODE -ne 0) { throw "7z 失败，退出码 $LASTEXITCODE" }

        # 校验归档完整性
        & $SevenZip t $packFile | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "7z 完整性校验失败：$packFile" }
    }
    finally {
        Pop-Location
        Remove-Item -LiteralPath $stageRoot -Recurse -Force -ErrorAction SilentlyContinue
    }

    $zipSize = (Get-Item -LiteralPath $packFile).Length / 1MB
    Write-Host ("`n压缩完成：{0}（{1:N2} MB）" -f $packFile, $zipSize) -ForegroundColor Green

    # 压缩成功后镜像 exe 到套装目录（不清空套装其他文件），并补齐通用配置。
    Sync-ExeToBundle
    exit 0
}

# ===== -CopyExe 仅复制 exe 到套装（不压缩；默认不杀进程，占用时提示加 -Kill） =====
if ($CopyExe) {
    if ($doKill) { Stop-StaleProcesses }
    Sync-ExeToBundle
    Write-Host "`n复制 exe 完成。" -ForegroundColor Green
    exit 0
}
