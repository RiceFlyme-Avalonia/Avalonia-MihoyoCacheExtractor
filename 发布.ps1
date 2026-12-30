<#
.SYNOPSIS
    哈游启动器视频图片提取（Avalonia 12）一键 Debug / 发布 / 压缩。

.DESCRIPTION
    -Debug    清理 bin\Debug 后干净重建（默认不启动）。
    -Publish  Release 自包含单文件（IL 裁剪）发布到桌面【哈游启动器视频图片提取】，
              config.json 随 exe 放在同目录（不打入单文件包，便于持久改写），剔除 pdb。
    -Compress 把桌面发布目录用 7z 极限压缩为桌面【哈游启动器视频图片提取_v<版本>.7z】，
              归档内保留同名顶层文件夹；同名历史包自动加时间戳，绝不覆盖（备份保留）。

    默认不结束残留进程、不做启动冒烟（遵循工程偏好）；需要时用 -Kill / -Smoke。
    本工具零 PowerShell 依赖，不携带 pwsh 运行时；不做套装目录镜像同步。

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
    [switch]$Smoke
)

$ErrorActionPreference = 'Stop'
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch {}
$OutputEncoding = [System.Text.Encoding]::UTF8

# ---------- 路径常量 ----------
$SdkRoot    = 'D:\SoftwareDir\补丁驱动\DotnetSDK'
$ProjectDir = 'D:\ToolBox\哈游启动器视频图片提取'
$Csproj     = Join-Path $ProjectDir 'MihoyoCacheExtractor.csproj'
$Desktop    = [Environment]::GetFolderPath('Desktop')
$AppName    = '哈游启动器视频图片提取'
$PublishDir = Join-Path $Desktop $AppName
$PublishExe = 'MihoyoCacheExtractor.exe'
$DebugExe   = Join-Path $ProjectDir 'bin\Debug\net10.0-windows\MihoyoCacheExtractor.exe'
$DebugDir   = Join-Path $ProjectDir 'bin\Debug'
$PublishLog = Join-Path $env:TEMP 'mhy_extractor_publish.log'
$ProcessNames = @('MihoyoCacheExtractor')

# 随包配置（csproj 已设 ExcludeFromSingleFile，发布时会复制到 exe 旁；此处仅兜底）
$ConfigName = 'config.json'
$DefaultConfig = Join-Path $ProjectDir $ConfigName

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
if (-not $Debug -and -not $Publish -and -not $Compress) {
    Write-Host '用法：' -ForegroundColor Yellow
    Write-Host '  pwsh .\发布.ps1 -Debug      # Debug 干净重建'
    Write-Host '  pwsh .\发布.ps1 -Publish    # Release 自包含单文件发布到桌面'
    Write-Host '  pwsh .\发布.ps1 -Compress  # 桌面发布目录极限压缩为带版本号 7z'
    Write-Host '  版本号：搭配 -Debug/-Publish 加 -Version 1.6.0（或 v1.6.0）' -ForegroundColor DarkGray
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

    if (Test-Path -LiteralPath $PublishDir) {
        Remove-Item -LiteralPath $PublishDir -Recurse -Force -ErrorAction SilentlyContinue
        if (Test-Path -LiteralPath $PublishDir) {
            Start-Sleep -Milliseconds 500
            Remove-Item -LiteralPath $PublishDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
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
    $packFile = Join-Path $Desktop "$AppName`_v$ver.7z"
    # 历史版本包保留：同名已存在时追加时间戳，绝不覆盖。
    if (Test-Path -LiteralPath $packFile) {
        $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
        $packFile = Join-Path $Desktop "$AppName`_v$ver`_$stamp.7z"
        Write-Host "同名包已存在，改用时间戳文件名：$(Split-Path -Leaf $packFile)" -ForegroundColor DarkYellow
    }

    Write-Step "7z 极限压缩 $srcDir -> $packFile"
    & $SevenZip a -t7z -sccUTF-8 $packFile "$srcDir" -mx=9 -m0=lzma2 -mfb=273 -ms=on -mmt=on -myx=9 '-xr!*.pdb' -y
    if ($LASTEXITCODE -ne 0) { throw "7z 失败，退出码 $LASTEXITCODE" }

    # 校验归档完整性
    & $SevenZip t $packFile | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "7z 完整性校验失败：$packFile" }

    $zipSize = (Get-Item -LiteralPath $packFile).Length / 1MB
    Write-Host ("`n完成：{0}（{1:N2} MB）" -f $packFile, $zipSize) -ForegroundColor Green
    exit 0
}
