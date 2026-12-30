using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace MihoyoCacheExtractor.Views;

/// <summary>视频列表行：序号/地址/状态，状态经 INotifyPropertyChanged 实时刷新。</summary>
public sealed class VideoRow : INotifyPropertyChanged
{
    public int Index { get; init; }
    public string Url { get; init; } = "";

    private string _status = "待处理";
    public string Status
    {
        get => _status;
        set
        {
            if (_status != value)
            {
                _status = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
            }
        }
    }

    public string FileName => VideoDownloadService.FileNameFromUrl(Url);

    /// <summary>是否已收到该文件的最终状态（校验完成/拼接完成/失败）；终态后忽略迟到的进行中进度，避免“比对中”回退。</summary>
    public bool IsFinal { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>图片导出列表行（填充后不变，无需属性通知）。</summary>
public sealed class ImageRow
{
    public string SourceName { get; init; } = "";
    public string SizeText { get; init; } = "";
    public string Ext { get; init; } = "";
    public string TargetPath { get; init; } = "";
    public string Status { get; init; } = "";
}

public partial class MainWindow : Window
{
    private readonly AppConfig _cfg = AppConfig.Load();
    private readonly ObservableCollection<VideoRow> _videos = new();
    private readonly ObservableCollection<ImageRow> _images = new();

    private bool _running;

    /// <summary>整批下载/校验已收尾：此后到达的进度回调一律忽略，防止 Dispatcher 队列里迟到的“校验中”覆盖最终结果。</summary>
    private bool _downloadProgressClosed;

    public MainWindow()
    {
        InitializeComponent();

        gridVideos.ItemsSource = _videos;
        gridImages.ItemsSource = _images;

        LoadConfigToUi();

        Closing += OnClosing;
        Opened += OnOpened;

        // 列宽按旧版算法显式分配（像素），避免星号列在窄宽时把固定列一起压缩；窗口缩放/切 Tab 实时重算。
        gridVideos.SizeChanged += (_, _) => LayoutVideoColumns();
        gridImages.SizeChanged += (_, _) => LayoutImageColumns();
        tabs.SelectionChanged += (_, _) => _ = RelayoutColumnsAfterLoad();

        if (ShotOptions.Active)
            _ = RunShotAsync();
    }

    // ===================== 配置 =====================

    private void LoadConfigToUi()
    {
        txtCache.Text = _cfg.CachePath;
        txtOutput.Text = _cfg.OutputDir;
        chkKill.IsChecked = _cfg.AutoKillLauncher;
        chkDownload.IsChecked = _cfg.DownloadVideos;
        chkImages.IsChecked = _cfg.ExportImages;
        chkAssemble.IsChecked = _cfg.AssembleFromCache;
    }

    private void SaveConfigFromUi()
    {
        _cfg.CachePath = (txtCache.Text ?? "").Trim();
        _cfg.OutputDir = (txtOutput.Text ?? "").Trim();
        _cfg.AutoKillLauncher = chkKill.IsChecked == true;
        _cfg.DownloadVideos = chkDownload.IsChecked == true;
        _cfg.ExportImages = chkImages.IsChecked == true;
        _cfg.AssembleFromCache = chkAssemble.IsChecked == true;
        _cfg.Save();
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e) => SaveConfigFromUi();

    // ===================== 浏览 / 打开 =====================

    private async void OnBrowseCache(object? sender, RoutedEventArgs e)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage == null) return;

        IStorageFolder? start = null;
        string? cur = txtCache.Text;
        if (!string.IsNullOrWhiteSpace(cur) && File.Exists(cur))
        {
            string? dir = Path.GetDirectoryName(cur);
            if (!string.IsNullOrEmpty(dir))
            {
                try { start = await storage.TryGetFolderFromPathAsync(dir); } catch { /* 忽略 */ }
            }
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "选择米哈游启动器缓存文件 data_1",
            AllowMultiple = false,
            SuggestedStartLocation = start,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("所有文件") { Patterns = new[] { "*.*" } }
            }
        });

        if (files.Count > 0)
            txtCache.Text = files[0].Path.LocalPath;
    }

    private async void OnBrowseOutput(object? sender, RoutedEventArgs e)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage == null) return;

        IStorageFolder? start = null;
        string cur = (txtOutput.Text ?? "").Trim();
        string startPath = Directory.Exists(cur)
            ? cur
            : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        try { start = await storage.TryGetFolderFromPathAsync(startPath); } catch { /* 忽略 */ }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择输出根文件夹（其下会创建“图片”“视频”子文件夹）",
            AllowMultiple = false,
            SuggestedStartLocation = start
        });

        if (folders.Count > 0)
            txtOutput.Text = folders[0].Path.LocalPath;
    }

    private async void OnOpenOutput(object? sender, RoutedEventArgs e)
    {
        string dir = (txtOutput.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(dir)) dir = AppConfig.DefaultOutputDir;
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = true });
            Log("已打开输出文件夹：" + dir);
        }
        catch (Exception ex)
        {
            Log("打开输出文件夹失败：" + ex.Message);
            await MessageDialog.ShowAsync(this, "提示", ex.Message, MessageKind.Warning);
        }
    }

    // ===================== 主流程 =====================

    private async void OnRun(object? sender, RoutedEventArgs e) => await RunAllAsync();

    private async Task RunAllAsync()
    {
        if (_running) return;
        SaveConfigFromUi();

        SetRunning(true);
        try
        {
            // 1) 图片缓存导出（不依赖 data_1）
            if (chkImages.IsChecked == true)
            {
                string dataDir = _cfg.ResolveCacheDataDir();
                string outputDir = _cfg.OutputDir;
                Log("===== 开始导出 f_ 图片缓存 =====");
                var imgRes = await Task.Run(() =>
                    ImageCacheService.Export(dataDir, AppConfig.ImageMinBytes, outputDir, Log, CancellationToken.None));
                FillImageList(imgRes);
            }

            // 2) 提取 webm 链接
            List<string> urls = await EnsureUrlsAsync();

            // 3) 直接下载（失败时按选项用缓存分片拼接兜底）
            if (chkDownload.IsChecked == true && urls.Count > 0)
                await DownloadUrlsAsync(urls);
            else if (urls.Count == 0)
                Log("未找到 .webm 链接：请确认前缀正确，或该缓存中确实包含 .webm 视频。");

            Log("===== 全部任务结束。输出目录：" + _cfg.OutputDir);
        }
        catch (Exception ex)
        {
            Log("执行失败：" + ex.Message);
            await MessageDialog.ShowAsync(this, "执行失败", ex.Message, MessageKind.Error);
        }
        finally
        {
            SetRunning(false);
        }
    }

    /// <summary>读取 data_1 并提取去重 URL，填充视频列表；不管理运行状态（由调用方负责）。</summary>
    private async Task<List<string>> EnsureUrlsAsync()
    {
        string cache = _cfg.ResolveCachePath();
        txtCache.Text = cache;

        if (!File.Exists(cache))
        {
            Log("找不到缓存文件 data_1：" + cache);
            await MessageDialog.ShowAsync(this, "提示",
                "找不到缓存文件：\n" + cache + "\n\n可点击“浏览…”手动选择 Cache_Data 下的 data_1。",
                MessageKind.Warning);
            return new List<string>();
        }

        string prefix = AppConfig.FixedPrefix;

        try
        {
            Log($"===== 读取缓存提取视频链接：{cache}");
            // 控件属性必须在 UI 线程读取：Task.Run 后台线程内访问 chkKill 会抛跨线程异常。
            bool killLauncherWhenLocked = chkKill.IsChecked == true;
            byte[] data = await Task.Run(() =>
                CacheService.ReadWithLockRetry(cache, killLauncherWhenLocked, Log, CancellationToken.None));
            Log($"已读取 {data.Length:N0} 字节，搜索 .webm 链接…");

            ExtractResult extracted = await Task.Run(() => CacheService.Extract(data, prefix));
            FillVideoList(extracted.Urls);
            Log($"发现 .webm 引用 {extracted.WebmOccurrences} 处，去重后 {extracted.UniqueCount} 个链接。");
            return extracted.Urls;
        }
        catch (Exception ex)
        {
            Log("提取失败：" + ex.Message);
            await MessageDialog.ShowAsync(this, "提取失败", ex.Message, MessageKind.Error);
            return new List<string>();
        }
    }

    private async Task DownloadOneAsync(string url)
    {
        if (_running) return;
        SaveConfigFromUi();
        SetRunning(true);
        try
        {
            await DownloadUrlsAsync(new List<string> { url });
        }
        finally
        {
            SetRunning(false);
        }
    }

    private async Task<VideoDownloadResult> DownloadUrlsAsync(List<string> urls)
    {
        // UI 线程先快照所有控件/配置值，再把“下载 + 分片拼接 + SHA256 校验”整体放到线程池：
        // 校验含数十 MB 同步磁盘/哈希运算，若留在 UI 线程会造成窗口假死、进度无法刷新。
        string outDir = _cfg.OutputDir;
        int timeoutSec = _cfg.DownloadTimeoutSec;
        string dataDir = _cfg.ResolveCacheDataDir();
        bool assembleFallback = chkAssemble.IsChecked == true;

        Log($"开始处理 {urls.Count} 个视频，输出目录：{Path.Combine(outDir, "视频")}");
        _downloadProgressClosed = false;

        var result = await Task.Run(() => VideoDownloadService.DownloadAllAsync(
            urls, outDir, timeoutSec, Log, OnVideoProgress, CancellationToken.None,
            dataDir, assembleFallback));

        // 回到 UI 线程：先关闭进度入口，再用最终结果统一覆盖，杜绝迟到的“校验中”回调回退状态。
        _downloadProgressClosed = true;
        ApplyVideoResults(result);
        return result;
    }

    private void OnVideoProgress(VideoProgress p)
    {
        // 服务回调来自线程池，统一切回 UI 线程更新行。
        Dispatcher.UIThread.Post(() => UpdateVideoRow(p));
    }

    private void UpdateVideoRow(VideoProgress p)
    {
        // 整批已收尾：丢弃 Dispatcher 队列中残留的旧进度，避免覆盖 ApplyVideoResults 的最终状态。
        if (_downloadProgressClosed) return;

        var row = FindVideoRow(p.FileName);
        if (row == null) return;

        // 服务端明确的终态（校验完成/拼接完成/失败）：直接采用并锁定，后续进行中消息不得回退。
        if (!string.IsNullOrEmpty(p.FinalStatus))
        {
            row.Status = p.FinalStatus;
            row.IsFinal = true;
            return;
        }

        // 单行已终态后，忽略乱序/迟到的“连接中/下载中/校验中”等进行中阶段。
        if (row.IsFinal) return;

        string state;
        if (p.Phase == "下载中" && p.TotalBytes > 0)
        {
            double pct = 100.0 * p.ReadBytes / p.TotalBytes;
            state = $"下载中 {pct:0}%（{p.ReadBytes / 1048576.0:F1}/{p.TotalBytes / 1048576.0:F1} MiB）";
        }
        else if (p.Phase == "完成")
            state = $"已完成 {p.ReadBytes / 1048576.0:F2} MiB";
        else if (p.Phase == "跳过")
            state = "已存在且大小一致，跳过";
        else if (p.Phase == "拼接中")
            state = "正在拼接缓存分片…";
        else if (p.Phase == "校验中")
            state = "正在与下载文件比对…";
        else if (p.Phase == "失败")
            state = "下载失败";
        else
            state = "连接中…";

        row.Status = state;
    }

    private void ApplyVideoResults(VideoDownloadResult result)
    {
        foreach (var item in result.Items)
        {
            // 优先按 URL 精确匹配（最稳定），回退按派生文件名匹配。
            var row = FindVideoRowByUrl(item.Url) ?? FindVideoRow(item.FileName);
            if (row != null)
            {
                row.Status = item.Status;
                row.IsFinal = true;
            }
        }
    }

    private VideoRow? FindVideoRow(string fileName)
    {
        foreach (var row in _videos)
        {
            if (string.Equals(row.FileName, fileName, StringComparison.OrdinalIgnoreCase))
                return row;
        }
        return null;
    }

    private VideoRow? FindVideoRowByUrl(string url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        foreach (var row in _videos)
        {
            if (string.Equals(row.Url, url, StringComparison.OrdinalIgnoreCase))
                return row;
        }
        return null;
    }

    // ===================== 列表填充 / 复制 / 保存 =====================

    private List<string> GetUrls() => _videos.Select(v => v.Url).ToList();

    private void FillVideoList(List<string> urls)
    {
        _videos.Clear();
        for (int i = 0; i < urls.Count; i++)
        {
            _videos.Add(new VideoRow
            {
                Index = i + 1,
                Url = urls[i],
                Status = "待处理"
            });
        }
        tabVideos.Header = $"视频链接（{urls.Count}）";
        UpdateLinkButtonsState();
    }

    private void FillImageList(ImageExportResult r)
    {
        _images.Clear();
        foreach (var it in r.Items)
        {
            string size = it.Bytes >= 1048576
                ? $"{it.Bytes / 1048576.0:F2} MiB"
                : $"{it.Bytes / 1024.0:F1} KiB";
            _images.Add(new ImageRow
            {
                SourceName = it.SourceName,
                SizeText = size,
                Ext = string.IsNullOrEmpty(it.Ext) ? "-" : "." + it.Ext,
                TargetPath = it.TargetPath,
                Status = it.Status
            });
        }
        tabImages.Header = $"导出的图片（{r.Exported + r.SkippedExists}）";
    }

    private async void OnCopy(object? sender, RoutedEventArgs e) => await CopyAllAsync();

    private async Task CopyAllAsync()
    {
        if (_running) return;
        SaveConfigFromUi();

        var urls = GetUrls();
        if (urls.Count == 0)
        {
            Log("列表为空，先从缓存提取链接…");
            urls = await EnsureUrlsAsync();
            if (urls.Count == 0)
            {
                await MessageDialog.ShowAsync(this, "提示", "当前没有可复制的链接。", MessageKind.Info);
                return;
            }
        }

        SetRunning(true);
        try
        {
            bool newlyEnabled = ClipboardHistory.EnsureEnabled(Log);
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            int ok = await ClipboardHistory.CopyLinesAsync(clipboard, urls, Log, CancellationToken.None);
            Log($"已逐条复制 {ok}/{urls.Count} 个链接到剪贴板（剪贴板历史）。按 Win+V 可查看并选择任意一条。");

            string tip = newlyEnabled
                ? $"已逐条复制 {ok} 个链接，并自动开启 Windows 剪贴板历史记录。\n\n请按 Win+V 打开剪贴板历史，选择要粘贴的链接。\n若 Win+V 未立即出现，可在“设置 → 系统 → 剪贴板”确认开启，或重启资源管理器。"
                : $"已逐条复制 {ok} 个链接。\n\n请按 Win+V 打开剪贴板历史，选择要粘贴的链接。";
            await MessageDialog.ShowAsync(this, "复制完成", tip, MessageKind.Info);
        }
        catch (Exception ex)
        {
            Log("复制失败：" + ex.Message);
            await MessageDialog.ShowAsync(this, "复制失败", "复制失败：" + ex.Message, MessageKind.Error);
        }
        finally
        {
            SetRunning(false);
        }
    }

    private async void OnSave(object? sender, RoutedEventArgs e) => await SaveResultsAsync();

    private async Task SaveResultsAsync()
    {
        if (_running) return;
        SaveConfigFromUi();

        var urls = GetUrls();
        if (urls.Count == 0)
        {
            Log("列表为空，先从缓存提取链接…");
            urls = await EnsureUrlsAsync();
            if (urls.Count == 0)
            {
                await MessageDialog.ShowAsync(this, "提示", "当前没有可保存的链接。", MessageKind.Info);
                return;
            }
        }

        try
        {
            // 直接保存到输出文件夹，不弹保存对话框；固定文件名，重复保存覆盖。
            Directory.CreateDirectory(_cfg.OutputDir);
            string target = Path.Combine(_cfg.OutputDir, "webm链接.txt");
            await Task.Run(() => File.WriteAllLines(target, urls, new UTF8Encoding(true)));
            Log($"已直接保存 {urls.Count} 个链接到：{target}");
            FlashButton(btnSave, "已保存 ✓");
        }
        catch (Exception ex)
        {
            Log("保存 TXT 失败：" + ex.Message);
            await MessageDialog.ShowAsync(this, "保存失败", "保存失败：" + ex.Message, MessageKind.Error);
        }
    }

    private async void OnVideoDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (gridVideos.SelectedItem is VideoRow row)
            await DownloadOneAsync(row.Url);
    }

    // ===================== 运行状态 / 尺寸 =====================

    private void SetRunning(bool running)
    {
        _running = running;

        btnRun.IsEnabled = !running;
        btnOpenOut.IsEnabled = !running;
        btnBrowseCache.IsEnabled = !running;
        btnBrowseOutput.IsEnabled = !running;
        chkKill.IsEnabled = !running;
        chkDownload.IsEnabled = !running;
        chkImages.IsEnabled = !running;
        chkAssemble.IsEnabled = !running;
        txtCache.IsEnabled = !running;
        txtOutput.IsEnabled = !running;

        if (running)
        {
            btnCopy.IsEnabled = false;
            btnSave.IsEnabled = false;
        }
        else
        {
            UpdateLinkButtonsState();
        }
    }

    /// <summary>按当前视频链接数量启用/禁用“复制全部链接”“保存链接 TXT”；运行中由 SetRunning 统一管理。</summary>
    private void UpdateLinkButtonsState()
    {
        if (_running) return;
        bool hasLinks = _videos.Count > 0;
        btnCopy.IsEnabled = hasLinks;
        btnSave.IsEnabled = hasLinks;
    }

    /// <summary>保存成功后的按钮内联反馈（不新增弹窗、不改变布局）。</summary>
    private async void FlashButton(Button button, string tempText)
    {
        string? original = button.Content as string;
        button.Content = tempText;
        await Task.Delay(1600);
        button.Content = original;
    }

    /// <summary>各服务的进度/诊断回调。界面无运行日志框，仅输出到调试器（Release 下 Debug.WriteLine 被移除）；关键错误走弹窗与状态列。</summary>
    private void Log(string message)
    {
        Debug.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");
    }

    /// <summary>高 DPI / 小屏自适应：把窗口宽高与最小尺寸钳制在当前屏幕工作区内并居中，避免超出屏幕或横向裁切。</summary>
    private void OnOpened(object? sender, EventArgs e)
    {
        FitToScreen();
        _ = RelayoutColumnsAfterLoad();
    }

    // ===================== 表格列宽（对齐旧版 WinForms 分配算法） =====================

    /// <summary>显式像素列宽（DataGridLength 单参构造默认单位在不同版本可能为 Star，必须指定 Pixel）。</summary>
    private static DataGridLength Px(double value) =>
        new(value, DataGridLengthUnitType.Pixel);

    private void LayoutVideoColumns()
    {
        if (gridVideos.Columns.Count < 3) return;
        double w = gridVideos.Bounds.Width;
        if (w <= 0) return;

        const double idxW = 64; // Avalonia 表头内边距比 WinForms 大，序号列略宽
        double remain = Math.Max(0, w - idxW - 2);
        double videoW = remain * 0.62;
        double statusW = remain - videoW;
        if (videoW < 170) videoW = 170;
        if (statusW < 150) statusW = 150;

        gridVideos.Columns[0].Width = Px(idxW);
        gridVideos.Columns[1].Width = Px(videoW);
        gridVideos.Columns[2].Width = Px(statusW);
    }

    private void LayoutImageColumns()
    {
        if (gridImages.Columns.Count < 5) return;
        double w = gridImages.Bounds.Width;
        if (w <= 0) return;

        // Avalonia 字体/单元格内边距比 WinForms 宽，“3.31 MiB”“.webp”需要比旧版略宽的列。
        const double c0 = 128, c1 = 98, c2 = 80, c4 = 168;
        double c3 = Math.Max(160, w - c0 - c1 - c2 - c4 - 4);

        gridImages.Columns[0].Width = Px(c0);
        gridImages.Columns[1].Width = Px(c1);
        gridImages.Columns[2].Width = Px(c2);
        gridImages.Columns[3].Width = Px(c3);
        gridImages.Columns[4].Width = Px(c4);
    }

    /// <summary>窗口打开/标签切换后等布局完成再分配；未选中的 Tab 首次 ActualWidth 为 0。</summary>
    private async Task RelayoutColumnsAfterLoad()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        LayoutVideoColumns();
        LayoutImageColumns();
    }

    private void FitToScreen()
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen == null) return;

        var area = screen.WorkingArea; // 物理像素
        double scale = screen.Scaling <= 0 ? 1.0 : screen.Scaling;
        double maxWDip = area.Width / scale - 16;
        double maxHDip = area.Height / scale - 16;

        if (MinWidth > maxWDip) MinWidth = maxWDip;
        if (MinHeight > maxHDip) MinHeight = maxHDip;

        double wDip = Math.Max(Math.Min(Width, maxWDip), MinWidth);
        double hDip = Math.Max(Math.Min(Height, maxHDip), MinHeight);
        Width = wDip;
        Height = hDip;

        int physW = (int)(wDip * scale);
        int physH = (int)(hDip * scale);
        int px = area.X + Math.Max(0, (area.Width - physW) / 2);
        int py = area.Y + Math.Max(0, (area.Height - physH) / 2);
        Position = new PixelPoint(px, py);
    }

    // ===================== 截图自检（--shot / --fillshot） =====================

    /// <summary>仅供 --fillshot 截图自检填充样例数据。</summary>
    internal void LoadDemoForShot()
    {
        FillVideoList(new List<string>
        {
            "https://launcher-webstatic.mihoyo.com/launcher-public/2026/12/16/582bd9b48d13ca7bcc5efbc49a73ae05_8502257701363062195.webm",
            "https://launcher-webstatic.mihoyo.com/launcher-public/2026/10/28/23bb82e77d271193e9e9da25aa9e026f_500896509362557603.webm"
        });
        if (_videos.Count > 0)
            _videos[0].Status = "已下载 18.37 MiB；缓存分片拼接校验一致";

        var img = new ImageExportResult
        {
            ImageDir = Path.Combine(_cfg.OutputDir, "图片"),
            Exported = 2,
            SkippedExists = 0
        };
        img.Items.Add(new ImageFileItem
        {
            SourceName = "f_000007", Bytes = 3466794, Ext = "webp",
            TargetPath = Path.Combine(img.ImageDir, "f_000007.webp"), Status = "已导出"
        });
        img.Items.Add(new ImageFileItem
        {
            SourceName = "f_000018", Bytes = 3382174, Ext = "webp",
            TargetPath = Path.Combine(img.ImageDir, "f_000018.webp"), Status = "已导出"
        });
        img.Items.Add(new ImageFileItem
        {
            SourceName = "f_000025", Bytes = 1048576, Ext = "", TargetPath = "",
            Status = "视频缓存分块（WebM/Matroska 头），已跳过"
        });
        FillImageList(img);
    }

    private async Task RunShotAsync()
    {
        string baseDir = AppContext.BaseDirectory;
        try
        {
            if (ShotOptions.Mode == "uicheck")
            {
                await RunUiCheckAsync(baseDir);
                return;
            }

            if (ShotOptions.Width is double w)
            {
                MinWidth = Math.Min(MinWidth, w);
                Width = w;
            }

            await Task.Delay(450);

            if (ShotOptions.Mode == "holdfill")
            {
                LoadDemoForShot();
                tabs.SelectedIndex = ShotOptions.HoldTab == "images" ? 1 : 0;
                await RelayoutColumnsAfterLoad();
                await Task.Delay(ShotOptions.HoldSeconds * 1000);
            }
            else if (ShotOptions.Mode == "fillshot")
            {
                LoadDemoForShot();
                await Task.Delay(550);
                await CaptureAsync(ShotOptions.Png1 ?? Path.Combine(baseDir, "shot_videos.png"));

                tabs.SelectedIndex = 1;
                await Task.Delay(550);
                await CaptureAsync(ShotOptions.Png2 ?? Path.Combine(baseDir, "shot_images.png"));
            }
            else
            {
                await CaptureAsync(ShotOptions.Png1 ?? Path.Combine(baseDir, "shot.png"));
            }
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(Path.Combine(baseDir, "shot_error.txt"), ex.ToString(), new UTF8Encoding(true)); }
            catch { /* 忽略 */ }
        }
        finally
        {
            Close();
        }
    }

    /// <summary>
    /// --uicheck：在真实 UI 线程上点击等价地执行 RunAllAsync，强制关闭下载/图片导出/退出启动器，
    /// 只验证“读取 data_1 → 提取链接 → 填充视频列表”这条曾在后台线程访问 chkKill 的链路；
    /// 结果写 uicheck_result.txt，弹窗写 uicheck_dialogs.txt，随后由 RunShotAsync 的 finally 关窗退出。
    /// </summary>
    private async Task RunUiCheckAsync(string baseDir)
    {
        var lines = new List<string>();
        string dialogPath = Path.Combine(baseDir, "uicheck_dialogs.txt");
        try { if (File.Exists(dialogPath)) File.Delete(dialogPath); } catch { /* 忽略 */ }

        try
        {
            bool verify = ShotOptions.UiVerify;

            // 图片导出与结束启动器在自检中始终关闭（避免写图片/杀进程）。
            chkImages.IsChecked = false;
            chkKill.IsChecked = false;
            // verify 模式允许下载/校验：若视频已存在会跳过下载 body，仅执行缓存分片拼接 + SHA256 比对。
            chkDownload.IsChecked = verify;
            chkAssemble.IsChecked = verify;

            await RunAllAsync();

            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            await Task.Delay(300); // 等 Dispatcher 队列里残留进度回调排空

            lines.Add($"mode={(verify ? "verify" : "extract-only")}");
            lines.Add($"videos={_videos.Count}");
            lines.Add($"images={_images.Count}");
            lines.Add($"running={_running}");
            lines.Add($"tabVideoHeader={tabVideos.Header}");
            lines.Add($"btnCopyEnabled={btnCopy.IsEnabled}");
            lines.Add($"btnSaveEnabled={btnSave.IsEnabled}");
            for (int i = 0; i < _videos.Count; i++)
                lines.Add($"  row{i + 1}\tfinal={_videos[i].IsFinal}\t{_videos[i].Status}");

            bool hasDialog = File.Exists(dialogPath);
            lines.Add($"dialogs={hasDialog}");
            if (hasDialog)
                lines.Add("---- dialogs ----" + Environment.NewLine + File.ReadAllText(dialogPath, Encoding.UTF8));

            bool stuck = _videos.Any(v =>
                v.Status.Contains("比对", StringComparison.Ordinal) ||
                v.Status.Contains("下载中", StringComparison.Ordinal) ||
                v.Status.Contains("拼接中", StringComparison.Ordinal) ||
                v.Status.Contains("连接中", StringComparison.Ordinal));

            bool ok = _videos.Count > 0 && !hasDialog && !_running
                      && (!verify || (!stuck && _videos.All(v => v.IsFinal)));
            lines.Insert(0, ok ? "UICHECK_OK" : (stuck ? "UICHECK_STUCK" : "UICHECK_FAIL"));
        }
        catch (Exception ex)
        {
            lines.Insert(0, "UICHECK_EXCEPTION");
            lines.Add(ex.ToString());
        }

        File.WriteAllLines(Path.Combine(baseDir, "uicheck_result.txt"), lines, new UTF8Encoding(true));
    }

    private async Task CaptureAsync(string path)
    {
        // 等布局/渲染队列排空，保证 DataGrid 行与列宽已就绪。
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        await Task.Delay(120);

        double scale = Screens.ScreenFromWindow(this)?.Scaling ?? 1.0;
        if (scale <= 0) scale = 1.0;
        int pw = Math.Max(1, (int)Math.Round(ClientSize.Width * scale));
        int ph = Math.Max(1, (int)Math.Round(ClientSize.Height * scale));

        var rtb = new RenderTargetBitmap(new PixelSize(pw, ph), new Vector(96.0 * scale, 96.0 * scale));
        rtb.Render(this);
        using (var fs = File.Create(path))
            rtb.Save(fs, new PngBitmapEncoderOptions());
    }
}
