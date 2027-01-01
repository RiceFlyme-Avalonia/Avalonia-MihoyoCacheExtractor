# Avalonia-MihoyoCacheExtractor 米游启动视图提取

基于 **Avalonia UI 12 + .NET 10（C#）** 的米哈游启动器本地缓存提取工具：从启动器网页缓存（`data_1` 与 `f_*` 分片）中提取 `launcher-public` 下的视频链接与图片，支持直接下载、下载失败时用本地缓存分片拼接还原视频、导出 webp 图片，以及复制 / 保存链接。

> 当前版本：**v2.0.1**　|　目标框架：`net10.0-windows`　|　平台：Windows 10/11 x64

## 功能特性

- **链接提取**：读取启动器缓存文件 `data_1`，搜索固定前缀 `https://launcher-webstatic.mihoyo.com/launcher-public/` 到 `.webm` 的内容，自动去重并按顺序展示。
- **视频下载**：勾选“直接下载视频”后将 webm 保存到输出目录的 `视频` 子文件夹（不调用浏览器）；目标文件已存在且大小一致时自动跳过。
- **缓存校验与拼接还原**：下载完成后用本地缓存分片对视频做 SHA256 校验；网络不可用、下载失败或校验不一致时，可按序拼接缓存中的视频分块（每块不超过 1 MiB）还原 `.webm`。
- **图片导出**：将缓存目录中**严格大于 1 MiB** 的 `f_*` 文件按原文件名导出为 `.webp`；恰好 1 MiB 的文件视为视频满块 / 首块，不导出为图片。
- **链接工具**：
  - “复制全部链接”逐条写入剪贴板，并在剪贴板历史未启用时自动开启该功能；
  - “保存链接 TXT”直接保存到输出文件夹，不弹出保存对话框；
  - 没有链接时，复制 / 保存按钮自动置灰，提取到链接后恢复。
- **占用处理**：可选“文件被占用时退出米哈游启动器”，在缓存文件被进程独占时自动结束启动器后重试。
- **缓存路径自动定位**：默认读取 `%AppData%\miHoYo\HYP\1_1\fedata\Cache\Cache_Data\data_1`；路径不存在时在 `%AppData%\miHoYo\HYP` 下按版本目录自动搜索最新的 `data_1`，也可手动选择缓存文件。
- **输出目录**：默认 `桌面\米哈游缓存提取`，其下分 `视频`、`图片` 两个子文件夹。
- **体验细节**：高 DPI 自适应、单实例重复启动时唤醒已有窗口、中文界面、紧凑表格布局。
- **零 PowerShell 依赖**：纯 C# / .NET 实现，自包含单文件发布，无需安装 .NET 运行时，也不依赖 PowerShell。

<!-- SCREENSHOTS:START -->
## 界面预览

![视频链接与提取结果](docs/screenshots/01-main.png)

<!-- SCREENSHOTS:END -->

## 技术栈

- .NET 10（`net10.0-windows`）、C#、Avalonia UI 12.1.x、Avalonia.Controls.DataGrid
- `System.Net.Http` 下载、`System.Security.Cryptography` 校验、`System.IO` 缓存分片拼接
- 单文件自包含发布（`PublishSingleFile` + 压缩 + IL 裁剪）

## 环境要求

- Windows 10/11 x64；下载在线视频需要网络，拼接还原与图片导出可离线进行。
- 仅读取本机启动器缓存，不修改启动器文件、不绕过任何鉴权或付费限制。
- 开发构建需安装 [.NET 10 SDK](https://dotnet.microsoft.com/download)。

## 构建

```powershell
dotnet restore
dotnet build -c Release
```

```powershell
dotnet publish -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
  -p:PublishTrimmed=true -o publish
```

或直接使用工程内的 `发布.ps1`：

```powershell
pwsh .\发布.ps1 -Publish -Version 2.0.1
pwsh .\发布.ps1 -Compress
```

## 目录结构

```
Avalonia-MihoyoCacheExtractor/
├─ Views/                 # 主窗口、消息对话框 AXAML
├─ App.axaml(.cs)
├─ Program.cs             # 入口、单实例唤醒、自检参数
├─ AppConfig.cs           # config.json 读写与默认路径 / 自动定位
├─ Core.cs                # 链接提取、缓存扫描等核心逻辑
├─ VideoDownloadService.cs# 视频下载、进度与 SHA256 校验
├─ VideoCacheAssembler.cs # 缓存分片拼接还原 webm
├─ ImageCacheService.cs    # f_* 图片导出
├─ ClipboardHistory.cs    # 剪贴板逐条写入与历史启用
├─ config.json            # 出厂默认配置（路径留空时自动使用当前用户目录）
├─ ci/                    # GitHub Actions 构建打包脚本
└─ .github/workflows/     # tag 触发的自动构建 / Release
```

## 配置说明

`config.json` 位于程序 exe 同目录（UTF-8）。路径留空或删除该文件时，程序会使用当前用户的默认目录：

| 字段 | 说明 | 默认值 |
| --- | --- | --- |
| `CachePath` | 缓存文件 `data_1` 的完整路径；留空则自动搜索 | `""`（自动定位） |
| `OutputDir` | 输出根目录；留空使用桌面 `米哈游缓存提取` | `""`（桌面） |
| `AutoKillLauncher` | 文件被占用时自动退出米哈游启动器 | `true` |
| `DownloadVideos` | 提取后直接下载视频（不弹浏览器） | `true` |
| `ExportImages` | 导出大于 1 MiB 的 `f_*` 图片为 `.webp` | `true` |
| `AssembleFromCache` | 下载失败 / 无网络时用缓存分片拼接视频 | `true` |
| `DownloadTimeoutSec` | 单个视频下载超时（秒，范围 30–3600） | `300` |

> 说明：缓存中恰好 1 MiB 的 `f_*` 文件是视频分块（满块），不会被当作图片导出；图片阈值固定为“严格大于 1 MiB”，链接前缀固定，均不提供界面修改。

## 免责声明

- 本项目仅供个人学习、技术交流与本机缓存整理使用，按“现状”提供，不提供任何明示或默示担保。
- 提取的视频、图片等资源版权归 **米哈游 / HoYoverse** 及相关权利人所有；请遵守其用户协议与当地法律法规，请勿用于传播、商用、侵权或其他违规用途。
- 本工具仅读取本机已产生的缓存数据与官方公开 CDN 地址，不破解加密、不绕过访问控制、不上传任何数据。
- 因使用本工具产生的任何后果由使用者自行承担。


## 许可

本项目基于 [MIT License](LICENSE) 开源，版权所有 © 2026 RiceFlyme。

> 第三方组件（如 Avalonia 等 NuGet 依赖）遵循其各自许可证，具体以各依赖包内的 LICENSE 为准。
