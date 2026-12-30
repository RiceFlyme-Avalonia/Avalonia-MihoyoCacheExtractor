using System.Text;

namespace MihoyoCacheExtractor;

/// <summary>可编辑配置，持久化到 exe 同目录 config.json（UTF-8 BOM，便于记事本查看）。</summary>
public sealed class AppConfig
{
    public const long MiB = 1024L * 1024L;

    /// <summary>图片导出固定阈值：严格大于 1 MiB（恰好 1 MiB 的视频分块不导出）。</summary>
    public const long ImageMinBytes = MiB;

    /// <summary>视频分片固定大小上限：不超过 1 MiB（满块 1 MiB，尾块更小）。</summary>
    public const long VideoChunkMaxBytes = MiB;

    /// <summary>链接前缀固定，不允许在界面修改。</summary>
    public const string FixedPrefix = "https://launcher-webstatic.mihoyo.com/launcher-public/";

    /// <summary>URL 来源缓存文件 data_1。</summary>
    public string CachePath { get; set; } = DefaultCachePath;

    /// <summary>文件被独占时自动退出米哈游启动器。</summary>
    public bool AutoKillLauncher { get; set; } = true;

    /// <summary>提取到 webm 后直接下载。</summary>
    public bool DownloadVideos { get; set; } = true;

    /// <summary>导出大于阈值的 f_ 图片缓存。</summary>
    public bool ExportImages { get; set; } = true;

    /// <summary>网络不可用或下载失败时，用本地缓存分片拼接还原 webm。</summary>
    public bool AssembleFromCache { get; set; } = true;

    /// <summary>输出根目录（其下分“图片”“视频”子文件夹）。</summary>
    public string OutputDir { get; set; } = DefaultOutputDir;

    /// <summary>单个视频下载超时（秒）。</summary>
    public int DownloadTimeoutSec { get; set; } = 300;

    public static string DefaultCachePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        @"miHoYo\HYP\1_1\fedata\Cache\Cache_Data\data_1");

    public static string DefaultOutputDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        "米哈游缓存提取");

    private static string ConfigPath => Path.Combine(AppContext.BaseDirectory, "config.json");

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath, Encoding.UTF8);
                var cfg = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(json);
                if (cfg != null)
                {
                    cfg.Normalize();
                    return cfg;
                }
            }
        }
        catch
        {
            /* 配置损坏时回退默认值 */
        }
        return new AppConfig();
    }

    public void Save()
    {
        try
        {
            Normalize();
            var options = new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            string json = System.Text.Json.JsonSerializer.Serialize(this, options);
            File.WriteAllText(ConfigPath, json, new UTF8Encoding(true));
        }
        catch
        {
            /* 配置目录不可写不影响主流程 */
        }
    }

    private void Normalize()
    {
        if (string.IsNullOrWhiteSpace(OutputDir))
            OutputDir = DefaultOutputDir;
        if (DownloadTimeoutSec is < 30 or > 3600)
            DownloadTimeoutSec = 300;
    }

    /// <summary>配置的缓存路径不存在时，在 %AppData%\miHoYo\HYP 下按版本目录自动寻找最新的 data_1。</summary>
    public string ResolveCachePath()
    {
        if (!string.IsNullOrWhiteSpace(CachePath) && File.Exists(CachePath))
            return CachePath;

        string hyp = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "miHoYo", "HYP");

        if (Directory.Exists(hyp))
        {
            var candidates = new List<string>();
            try
            {
                // 常规结构：HYP\<版本或账号分片>\fedata\Cache\Cache_Data\data_1
                foreach (string verDir in Directory.GetDirectories(hyp))
                {
                    string p = Path.Combine(verDir, "fedata", "Cache", "Cache_Data", "data_1");
                    if (File.Exists(p)) candidates.Add(p);
                }

                if (candidates.Count == 0)
                {
                    candidates.AddRange(
                        Directory.GetFiles(hyp, "data_1", SearchOption.AllDirectories)
                            .Where(f => f.Replace('/', '\\')
                                .Contains(@"\fedata\Cache\Cache_Data\", StringComparison.OrdinalIgnoreCase)));
                }
            }
            catch
            {
                /* 枚举失败则回退原路径 */
            }

            var best = candidates
                .Select(p => new FileInfo(p))
                .OrderByDescending(f => f.LastWriteTime)
                .FirstOrDefault();

            if (best != null)
            {
                CachePath = best.FullName;
                return best.FullName;
            }
        }

        return CachePath;
    }

    /// <summary>data_1 所在的 Cache_Data 目录（f_* 图片缓存与 data_1 同目录）。</summary>
    public string ResolveCacheDataDir()
    {
        string cache = ResolveCachePath();
        string? dir = Path.GetDirectoryName(cache);
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            return dir;

        // 兜底：在 HYP 下找 Cache_Data 目录
        string hyp = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "miHoYo", "HYP");
        if (Directory.Exists(hyp))
        {
            try
            {
                var hit = Directory.GetDirectories(hyp, "Cache_Data", SearchOption.AllDirectories)
                    .OrderByDescending(d => new DirectoryInfo(d).LastWriteTime)
                    .FirstOrDefault();
                if (!string.IsNullOrEmpty(hit)) return hit;
            }
            catch { /* 忽略 */ }
        }
        return dir ?? string.Empty;
    }
}
