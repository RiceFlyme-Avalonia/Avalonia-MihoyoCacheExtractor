using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;

namespace MihoyoCacheExtractor;

/// <summary>
/// Avalonia 桌面宿主入口：代码页注册 → 无界面自检命令 → 单实例互斥 → 进入 Avalonia 生命周期。
/// 单实例锁名与 WinForms 版保持一致；重复运行时唤醒已运行实例的主窗口后退出。
/// </summary>
internal static class Program
{
    private const string MutexName = "Local\\MihoyoCacheExtractor_SingleInstance_v1";

    private static object? _instanceMutex;

    /// <summary>崩溃日志：未处理异常写 exe 旁 crash.log，便于绿色环境诊断。</summary>
    static Program()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try
            {
                File.WriteAllText(
                    Path.Combine(AppContext.BaseDirectory, "crash.log"),
                    e.ExceptionObject?.ToString() ?? "null");
            }
            catch { /* 日志失败不覆盖主流程 */ }
        };
    }

    [STAThread]
    public static int Main(string[] args)
    {
        // 注册 GBK(936) 等代码页（与其它 Avalonia 工程一致，兜底外部命令输出解码）。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        // ===== 隐藏的无界面命令（均在单实例互斥之前处理，便于自动化验证 / 直接产出文件）=====
        if (args.Length > 0 && args[0] == "--selftest")
            return SelfTest.Run(args);

        if (args.Length > 0 && args[0] == "--export-images")
            return CliJobs.ExportImages(args);

        if (args.Length > 0 && args[0] == "--download-videos")
            return CliJobs.DownloadVideos(args).GetAwaiter().GetResult();

        if (args.Length > 0 && args[0] == "--assemble")
            return CliJobs.Assemble(args);

        // 界面截图自检（仍启动 Avalonia，由 MainWindow 离屏渲染后退出），不参与单实例互斥。
        if (args.Length > 0 && args[0] == "--shot")
        {
            ShotOptions.Mode = "shot";
            ShotOptions.Png1 = args.Length >= 2 ? args[1] : null;
            if (args.Length >= 3 && double.TryParse(args[2], out double w))
                ShotOptions.Width = w;
        }
        else if (args.Length > 0 && args[0] == "--fillshot")
        {
            ShotOptions.Mode = "fillshot";
            ShotOptions.Png1 = args.Length >= 2 ? args[1] : null;
            ShotOptions.Png2 = args.Length >= 3 ? args[2] : null;
        }
        else if (args.Length > 0 && args[0] == "--holdfill")
        {
            // 填充样例并停留在指定 Tab 保持若干秒，供外部 PrintWindow 截真实窗口（离屏渲染对 DataGrid 测量不准）。
            ShotOptions.Mode = "holdfill";
            ShotOptions.HoldTab = args.Length >= 2 ? args[1] : "videos";
            ShotOptions.HoldSeconds = args.Length >= 3 && int.TryParse(args[2], out int hs) ? hs : 15;
        }
        else if (args.Length > 0 && (args[0] == "--uicheck" || args[0] == "--uicheck-verify"))
        {
            // --uicheck：仅提取链接；--uicheck-verify：额外走“已存在跳过下载 + 缓存拼接 SHA256 校验”全链路。
            ShotOptions.Mode = "uicheck";
            ShotOptions.Headless = true;
            ShotOptions.UiVerify = args[0] == "--uicheck-verify";
        }

        _instanceMutex = new Mutex(true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            WakeExistingInstance();
            return 0;
        }

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    /// <summary>唤醒已运行实例的主窗口（SW_RESTORE + SetForegroundWindow），第二实例随后退出。</summary>
    private static void WakeExistingInstance()
    {
        try
        {
            var peerPids = new HashSet<uint>();
            string pname = Process.GetCurrentProcess().ProcessName;
            foreach (var pr in Process.GetProcessesByName(pname))
            {
                if (pr.Id != Environment.ProcessId) peerPids.Add((uint)pr.Id);
            }
            if (peerPids.Count == 0) return;

            IntPtr firstTitled = IntPtr.Zero, firstVisible = IntPtr.Zero, firstAny = IntPtr.Zero;
            EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out uint wpid);
                if (!peerPids.Contains(wpid)) return true;
                if (h == IntPtr.Zero) return true;
                if (firstAny == IntPtr.Zero) firstAny = h;
                var sb = new StringBuilder(256);
                GetWindowText(h, sb, sb.Capacity);
                if (sb.Length > 0 && firstTitled == IntPtr.Zero) firstTitled = h;
                if (IsWindowVisible(h) && firstVisible == IntPtr.Zero) firstVisible = h;
                return true;
            }, IntPtr.Zero);

            IntPtr target = firstVisible != IntPtr.Zero ? firstVisible
                          : firstTitled != IntPtr.Zero ? firstTitled
                          : firstAny;
            if (target == IntPtr.Zero) return;
            ShowWindow(target, 9); // SW_RESTORE
            SetForegroundWindow(target);
        }
        catch { /* 唤醒失败不影响第二实例退出 */ }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}

internal static class SelfTest
{
    public static int Run(string[] args)
    {
        string baseDir = AppContext.BaseDirectory;
        try
        {
            var cfg = AppConfig.Load();
            string cache = args.Length >= 2 ? args[1] : cfg.ResolveCachePath();

            byte[] bytes = CacheService.ReadWithLockRetry(cache, false, _ => { }, CancellationToken.None);
            ExtractResult result = CacheService.Extract(bytes, AppConfig.FixedPrefix);

            var lines = new List<string>
            {
                $"cache={cache}",
                $"bytes={bytes.Length}",
                $"webmOccurrences={result.WebmOccurrences}",
                $"unique={result.UniqueCount}"
            };
            lines.AddRange(result.Urls);

            string dataDir = cfg.ResolveCacheDataDir();
            long minBytes = AppConfig.ImageMinBytes;
            lines.Add($"cacheDataDir={dataDir}");
            if (Directory.Exists(dataDir))
            {
                var big = Directory.GetFiles(dataDir, "f_*", SearchOption.TopDirectoryOnly)
                    .Select(p => new FileInfo(p))
                    .Where(f => f.Length > minBytes)
                    .OrderBy(f => f.Name)
                    .ToList();
                lines.Add($"f_gt_1MiB={big.Count}");
                foreach (var f in big)
                {
                    byte[] head = new byte[16];
                    int n;
                    using (var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read,
                               FileShare.ReadWrite | FileShare.Delete))
                        n = fs.Read(head, 0, head.Length);
                    string ext = ImageCacheService.DetectImageExt(head.AsSpan(0, n)) ?? "non-image";
                    lines.Add($"  {f.Name}\t{f.Length}\t{ext}");
                }

                var groups = VideoCacheAssembler.Scan(dataDir, null);
                lines.Add($"webmChunkGroups={groups.Count}");
                foreach (var g in groups)
                    lines.Add($"  group{g.Index + 1}\tblocks={g.Files.Count}\tbytes={g.TotalBytes}\ttrailing={g.HasTrailingChunk}");
            }

            File.WriteAllLines(Path.Combine(baseDir, "selftest_result.txt"), lines, new UTF8Encoding(true));
            return result.UniqueCount > 0 ? 0 : 2;
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(baseDir, "selftest_error.txt"), ex.ToString(), new UTF8Encoding(true));
            return 1;
        }
    }
}

internal static class CliJobs
{
    public static int ExportImages(string[] args)
    {
        string baseDir = AppContext.BaseDirectory;
        try
        {
            var cfg = AppConfig.Load();
            if (args.Length >= 2 && !string.IsNullOrWhiteSpace(args[1]))
                cfg.OutputDir = args[1];

            string dataDir = cfg.ResolveCacheDataDir();
            var sb = new StringBuilder();
            var r = ImageCacheService.Export(dataDir, AppConfig.ImageMinBytes, cfg.OutputDir,
                m => { lock (sb) sb.AppendLine(m); }, CancellationToken.None);

            sb.Insert(0,
                $"dataDir={dataDir}\r\nout={cfg.OutputDir}\r\nscanned={r.Scanned} sizeMatched={r.SizeMatched} " +
                $"exported={r.Exported} exists={r.SkippedExists} nonImage={r.SkippedNonImage} failed={r.Failed}\r\n" +
                $"imageDir={r.ImageDir}\r\n");
            foreach (var it in r.Items)
                sb.AppendLine($"{it.SourceName}\t{it.Bytes}\t{it.Ext}\t{it.Status}\t{it.TargetPath}");

            File.WriteAllText(Path.Combine(baseDir, "images_result.txt"), sb.ToString(), new UTF8Encoding(true));
            return r.Failed > 0 ? 1 : 0;
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(baseDir, "images_error.txt"), ex.ToString(), new UTF8Encoding(true));
            return 1;
        }
    }

    public static async Task<int> DownloadVideos(string[] args)
    {
        string baseDir = AppContext.BaseDirectory;
        try
        {
            var cfg = AppConfig.Load();
            if (args.Length >= 2 && !string.IsNullOrWhiteSpace(args[1]))
                cfg.OutputDir = args[1];

            string cache = cfg.ResolveCachePath();
            byte[] data = CacheService.ReadWithLockRetry(cache, false, _ => { }, CancellationToken.None);
            ExtractResult extracted = CacheService.Extract(data, AppConfig.FixedPrefix);

            var sb = new StringBuilder();
            sb.AppendLine($"cache={cache} bytes={data.Length} unique={extracted.UniqueCount}");

            var r = await VideoDownloadService.DownloadAllAsync(
                extracted.Urls, cfg.OutputDir, cfg.DownloadTimeoutSec,
                m => { lock (sb) sb.AppendLine(m); }, null, CancellationToken.None,
                cfg.ResolveCacheDataDir(), cfg.AssembleFromCache);

            sb.AppendLine($"downloaded={r.Downloaded} exists={r.SkippedExists} assembled={r.Assembled} " +
                          $"verified={r.Verified} failed={r.Failed} dir={r.VideoDir}");
            foreach (var it in r.Items)
                sb.AppendLine($"{it.FileName}\t{it.Bytes}\t{it.Status}\t{it.TargetPath}\t{it.Error}");

            File.WriteAllText(Path.Combine(baseDir, "videos_result.txt"), sb.ToString(), new UTF8Encoding(true));
            return r.Failed > 0 ? 1 : 0;
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(baseDir, "videos_error.txt"), ex.ToString(), new UTF8Encoding(true));
            return 1;
        }
    }

    /// <summary>离线拼接缓存分片到临时目录，并与输出目录中已下载的同大小 webm 做 SHA256 比对。</summary>
    public static int Assemble(string[] args)
    {
        string baseDir = AppContext.BaseDirectory;
        try
        {
            var cfg = AppConfig.Load();
            string outRoot = args.Length >= 2 && !string.IsNullOrWhiteSpace(args[1])
                ? args[1]
                : Path.Combine(Path.GetTempPath(), "mihoyo_assemble_test");
            string dataDir = args.Length >= 3 && !string.IsNullOrWhiteSpace(args[2])
                ? args[2]
                : cfg.ResolveCacheDataDir();

            Directory.CreateDirectory(outRoot);

            var sb = new StringBuilder();
            sb.AppendLine($"dataDir={dataDir}");
            sb.AppendLine($"out={outRoot}");

            var groups = VideoCacheAssembler.Scan(dataDir, m => { lock (sb) sb.AppendLine(m); });
            sb.AppendLine($"groups={groups.Count}");

            string dlDir = Path.Combine(cfg.OutputDir, "视频");

            List<string> urls = new();
            try
            {
                string data1 = cfg.ResolveCachePath();
                if (File.Exists(data1))
                {
                    byte[] data = CacheService.ReadWithLockRetry(data1, false, _ => { }, CancellationToken.None);
                    urls = CacheService.Extract(data, AppConfig.FixedPrefix).Urls;
                }
            }
            catch { /* 顺序映射为可选增强，失败时仅做等长哈希对比 */ }

            for (int gi = 0; gi < groups.Count; gi++)
            {
                var g = groups[gi];
                string fileName = $"缓存拼接验证_{g.Index + 1}_{g.TotalBytes}.webm";
                string target = Path.Combine(outRoot, fileName);
                string assembled = VideoCacheAssembler.AssembleToFile(
                    g, target, m => { lock (sb) sb.AppendLine(m); }, CancellationToken.None);

                long len = new FileInfo(assembled).Length;
                string sha = VideoCacheAssembler.Sha256File(assembled);
                sb.AppendLine($"ASSEMBLED\t{Path.GetFileName(assembled)}\tblocks={g.Files.Count}\ttrailing={g.HasTrailingChunk}\t{len}\t{sha}");

                string? match = VideoCacheAssembler.FindReferenceFile(dlDir, len);
                if (match != null)
                {
                    string shaDl = VideoCacheAssembler.Sha256File(match);
                    sb.AppendLine($"COMPARE\t{Path.GetFileName(match)}\t" +
                                  (string.Equals(sha, shaDl, StringComparison.OrdinalIgnoreCase) ? "MATCH" : "DIFF") +
                                  $"\t{sha}\t{shaDl}");
                }
                else
                {
                    string? preferredName = urls.Count == groups.Count
                        ? VideoDownloadService.FileNameFromUrl(urls[gi]) : null;
                    string? prefPath = preferredName != null ? Path.Combine(dlDir, preferredName) : null;
                    if (prefPath != null && File.Exists(prefPath))
                    {
                        var refInfo = new FileInfo(prefPath);
                        if (refInfo.Length > len)
                            sb.AppendLine($"COMPARE\tSIZE-MISMATCH\t{refInfo.Name}\tassembled={len}\tfull={refInfo.Length}\tmissing={refInfo.Length - len}");
                        else if (refInfo.Length < len)
                            sb.AppendLine($"COMPARE\tSIZE-LARGER\t{refInfo.Name}\tassembled={len}\tfull={refInfo.Length}");
                        else
                            sb.AppendLine($"COMPARE\tSIZE-EQUAL-HASH-DIFF\t{refInfo.Name}");
                    }
                    else
                    {
                        sb.AppendLine($"COMPARE\tno-equal-reference-for-{len}");
                    }
                }
            }

            File.WriteAllText(Path.Combine(baseDir, "assemble_result.txt"), sb.ToString(), new UTF8Encoding(true));
            return groups.Count > 0 ? 0 : 2;
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(baseDir, "assemble_error.txt"), ex.ToString(), new UTF8Encoding(true));
            return 1;
        }
    }
}

/// <summary>--shot / --fillshot 截图自检参数（Program 解析，MainWindow 离屏渲染后退出）。</summary>
internal static class ShotOptions
{
    public static string? Mode;
    public static string? Png1;
    public static string? Png2;
    public static double? Width;
    public static string HoldTab = "videos";
    public static int HoldSeconds = 15;
    /// <summary>无头自检：消息框不弹窗，改写 uicheck_dialogs.txt，避免无人值守时模态阻塞。</summary>
    public static bool Headless;
    /// <summary>uicheck 是否允许走下载/校验链路（视频已存在时仅跳过 body 并执行哈希校验）。</summary>
    public static bool UiVerify;
    public static bool Active => !string.IsNullOrEmpty(Mode);
}
