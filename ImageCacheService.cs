namespace MihoyoCacheExtractor;

public sealed class ImageFileItem
{
    public string SourceName { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public long Bytes { get; set; }
    public string Ext { get; set; } = "";
    public string TargetPath { get; set; } = "";
    public string Status { get; set; } = "";
}

public sealed class ImageExportResult
{
    public List<ImageFileItem> Items { get; } = new();
    public string ImageDir { get; set; } = "";
    public int Scanned;
    public int SizeMatched;
    public int Exported;
    public int SkippedExists;
    public int SkippedNonImage;
    public int Failed;
}

/// <summary>从 Cache_Data 目录导出 f_ 开头的大体积图片缓存：按文件头魔数识别真实格式并加扩展名，复制（不删除源文件）。</summary>
public static class ImageCacheService
{
    /// <summary>按前 16 字节魔数识别常见图片扩展名；无法识别返回 null（视频分块/二进制不会被误改成图片）。</summary>
    public static string? DetectImageExt(ReadOnlySpan<byte> h)
    {
        if (h.Length >= 12 &&
            h[0] == (byte)'R' && h[1] == (byte)'I' && h[2] == (byte)'F' && h[3] == (byte)'F' &&
            h[8] == (byte)'W' && h[9] == (byte)'E' && h[10] == (byte)'B' && h[11] == (byte)'P')
            return "webp";
        if (h.Length >= 8 && h[0] == 0x89 && h[1] == 0x50 && h[2] == 0x4E && h[3] == 0x47)
            return "png";
        if (h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF)
            return "jpg";
        if (h.Length >= 6 && h[0] == (byte)'G' && h[1] == (byte)'I' && h[2] == (byte)'F')
            return "gif";
        if (h.Length >= 2 && h[0] == (byte)'B' && h[1] == (byte)'M')
            return "bmp";
        return null;
    }

    public static ImageExportResult Export(string cacheDataDir, long minBytes, string outputRoot,
        Action<string> log, CancellationToken ct)
    {
        var result = new ImageExportResult();
        string imgDir = Path.Combine(outputRoot, "图片");
        Directory.CreateDirectory(imgDir);
        result.ImageDir = imgDir;

        if (!Directory.Exists(cacheDataDir))
        {
            log("缓存目录不存在：" + cacheDataDir);
            return result;
        }

        var files = Directory.GetFiles(cacheDataDir, "f_*", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
        result.Scanned = files.Count;
        log($"扫描缓存目录 {cacheDataDir}：共 {files.Count} 个 f_ 文件，图片阈值固定为严格大于 1 MiB（{minBytes:N0} 字节）。");

        foreach (string src in files)
        {
            ct.ThrowIfCancellationRequested();
            FileInfo fi;
            try { fi = new FileInfo(src); }
            catch { continue; }

            if (fi.Length <= minBytes) continue;
            result.SizeMatched++;

            byte[] head = new byte[16];
            int read;
            try
            {
                using var fs = new FileStream(src, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                read = fs.Read(head, 0, head.Length);
            }
            catch (Exception ex)
            {
                result.Failed++;
                log($"读取失败 {fi.Name}：{ex.Message}");
                result.Items.Add(new ImageFileItem
                {
                    SourceName = fi.Name, SourcePath = src, Bytes = fi.Length,
                    Status = "读取失败：" + ex.Message
                });
                continue;
            }

            string? ext = DetectImageExt(head.AsSpan(0, read));
            if (ext == null)
            {
                result.SkippedNonImage++;
                string guess = GuessVideoChunk(head.AsSpan(0, read));
                string status = string.IsNullOrEmpty(guess)
                    ? "非图片格式，已跳过"
                    : "视频缓存分块（" + guess + "），已跳过";
                result.Items.Add(new ImageFileItem
                {
                    SourceName = fi.Name, SourcePath = src, Bytes = fi.Length, Status = status
                });
                log($"跳过 {fi.Name}（{fi.Length:N0} 字节）：{status}。");
                continue;
            }

            string baseName = fi.Name;
            string target = Path.Combine(imgDir, baseName + "." + ext);

            if (File.Exists(target))
            {
                long existLen;
                try { existLen = new FileInfo(target).Length; }
                catch { existLen = -1; }

                if (existLen == fi.Length)
                {
                    result.SkippedExists++;
                    result.Items.Add(new ImageFileItem
                    {
                        SourceName = fi.Name, SourcePath = src, Bytes = fi.Length, Ext = ext,
                        TargetPath = target, Status = "已存在且大小相同，跳过"
                    });
                    log($"已存在，跳过：{Path.GetFileName(target)}");
                    continue;
                }

                int n = 1;
                string candidate;
                do
                {
                    candidate = Path.Combine(imgDir, $"{baseName}_{n}.{ext}");
                    n++;
                } while (File.Exists(candidate));
                target = candidate;
            }

            try
            {
                CopyShared(src, target);
                result.Exported++;
                result.Items.Add(new ImageFileItem
                {
                    SourceName = fi.Name, SourcePath = src, Bytes = fi.Length, Ext = ext,
                    TargetPath = target, Status = "已导出"
                });
                log($"导出图片：{Path.GetFileName(target)}（{fi.Length / 1024.0 / 1024.0:F2} MiB，.{ext}）");
            }
            catch (Exception ex)
            {
                result.Failed++;
                result.Items.Add(new ImageFileItem
                {
                    SourceName = fi.Name, SourcePath = src, Bytes = fi.Length, Ext = ext,
                    TargetPath = target, Status = "复制失败：" + ex.Message
                });
                log($"复制失败 {fi.Name}：{ex.Message}");
            }
        }

        log($"图片导出完成：新导出 {result.Exported}，已存在跳过 {result.SkippedExists}，非图片跳过 {result.SkippedNonImage}，失败 {result.Failed}。目录：{imgDir}");
        return result;
    }

    private static void CopyShared(string src, string dst)
    {
        using var inS = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var outS = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None);
        inS.CopyTo(outS);
    }

    /// <summary>识别视频分块头，仅用于日志提示（WebM/MP4 等），不参与导出。</summary>
    private static string GuessVideoChunk(ReadOnlySpan<byte> h)
    {
        if (h.Length >= 4 && h[0] == 0x1A && h[1] == 0x45 && h[2] == 0xDF && h[3] == 0xA3)
            return "WebM/Matroska 头";
        if (h.Length >= 12 && h[4] == (byte)'f' && h[5] == (byte)'t' && h[6] == (byte)'y' && h[7] == (byte)'p')
            return "MP4/ISO-BMFF 头";
        return "";
    }
}
