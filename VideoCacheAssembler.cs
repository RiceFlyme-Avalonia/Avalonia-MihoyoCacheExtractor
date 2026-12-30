using System.Security.Cryptography;

namespace MihoyoCacheExtractor;

/// <summary>一组按顺序拼接即可还原的 WebM 缓存分片（首块为 EBML 头，后续为等长数据块 + 较短尾块）。</summary>
public sealed class VideoChunkGroup
{
    public int Index;
    public List<string> Files { get; } = new();
    public List<string> Names { get; } = new();
    public long TotalBytes;
    public long FullChunkSize;
    /// <summary>是否检测到较短的尾块（仅表示该连续块序列结束；范围请求缓存下不等于整个视频完整）。</summary>
    public bool HasTrailingChunk;
    public string FirstName = "";
}

/// <summary>
/// 扫描 Cache_Data 中恰好按固定大小分块的 f_* 视频缓存，识别连续分片组并流式拼接，
/// 用于“有网下载后与下载文件比对”以及“无网/下载失败时离线还原 webm”。
/// </summary>
public static class VideoCacheAssembler
{
    public static bool IsWebmHead(ReadOnlySpan<byte> h) =>
        h.Length >= 4 && h[0] == 0x1A && h[1] == 0x45 && h[2] == 0xDF && h[3] == 0xA3;

    /// <summary>按文件名数字序号排序，识别每个 EBML 首块开启的连续分片组。</summary>
    public static List<VideoChunkGroup> Scan(string cacheDataDir, Action<string>? log = null)
    {
        var groups = new List<VideoChunkGroup>();
        if (!Directory.Exists(cacheDataDir))
            return groups;

        var files = Directory.GetFiles(cacheDataDir, "f_*", SearchOption.TopDirectoryOnly)
            .Select(p => new FileInfo(p))
            .OrderBy(f => TryGetSeq(f.Name))
            .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        VideoChunkGroup? cur = null;
        long fullSize = 0;

        void Close()
        {
            if (cur != null && cur.Files.Count > 0)
            {
                cur.TotalBytes = cur.Files.Sum(p => new FileInfo(p).Length);
                groups.Add(cur);
            }
            cur = null;
            fullSize = 0;
        }

        foreach (var fi in files)
        {
            long len = fi.Length;

            // 大于 1 MiB 的 f_ 文件是图片或其他大资源，不可能是视频分块；若正在收集序列则结束。
            if (len > AppConfig.VideoChunkMaxBytes)
            {
                if (cur != null)
                {
                    cur.HasTrailingChunk = false;
                    Close();
                }
                continue;
            }

            byte[] head4 = ReadHead(fi.FullName, 4);
            bool isHead = IsWebmHead(head4);

            if (isHead)
            {
                Close();
                cur = new VideoChunkGroup
                {
                    Index = groups.Count,
                    FirstName = fi.Name,
                    FullChunkSize = AppConfig.VideoChunkMaxBytes
                };
                fullSize = AppConfig.VideoChunkMaxBytes;
                cur.Files.Add(fi.FullName);
                cur.Names.Add(fi.Name);
                continue;
            }

            if (cur == null) continue;

            // 序号必须连续（f_ 编号为十六进制），避免把穿插在中间的其他缓存资源并入本组。
            int lastSeq = TryGetSeq(cur.Names[^1]);
            int thisSeq = TryGetSeq(fi.Name);
            bool seqContinuous = lastSeq >= 0 && thisSeq >= 0 && thisSeq == lastSeq + 1;
            if (!seqContinuous)
            {
                cur.HasTrailingChunk = false;
                Close();
                continue;
            }

            if (len == fullSize)
            {
                cur.Files.Add(fi.FullName);
                cur.Names.Add(fi.Name);
            }
            else
            {
                // 小于标准满块：尾块，纳入后本组结束（大于 1 MiB 的文件已在循环开头拦截）。
                cur.Files.Add(fi.FullName);
                cur.Names.Add(fi.Name);
                cur.HasTrailingChunk = true;
                Close();
            }
        }

        if (cur != null)
        {
            cur.HasTrailingChunk = false;
            Close();
        }

        foreach (var g in groups)
        {
            log?.Invoke(
                $"发现 WebM 缓存块序列 {g.Index + 1}：{g.Names.Count} 个文件，共 {g.TotalBytes:N0} 字节，" +
                (g.HasTrailingChunk ? "序列以较短块结束" : "未见较短尾块") +
                $"（首块 {g.FirstName}）；是否为完整视频需与下载文件大小核对。");
        }

        return groups;
    }

    /// <summary>
    /// 为某个 URL 选择匹配的分片组：优先按期望字节数精确匹配；
    /// 无长度信息时，若分片组数与 URL 数相等则按顺序对应；最后取第一个尚未使用的组。
    /// </summary>
    public static VideoChunkGroup? FindGroupForUrl(
        int urlIndex,
        IList<string> urls,
        long? expectedBytes,
        List<VideoChunkGroup> groups,
        HashSet<VideoChunkGroup> used,
        bool allowOrderFallback)
    {
        if (groups.Count == 0) return null;

        if (expectedBytes is > 0)
        {
            var bySize = groups.FirstOrDefault(g => !used.Contains(g) && g.TotalBytes == expectedBytes.Value);
            if (bySize != null)
            {
                used.Add(bySize);
                return bySize;
            }
        }

        // 顺序兜底只用于离线拼接（无网络、拿不到 Content-Length）；在线对比必须等长，不能按顺序错配。
        if (allowOrderFallback)
        {
            if (groups.Count == urls.Count &&
                urlIndex >= 0 && urlIndex < groups.Count &&
                !used.Contains(groups[urlIndex]))
            {
                used.Add(groups[urlIndex]);
                return groups[urlIndex];
            }

            var first = groups.FirstOrDefault(g => !used.Contains(g));
            if (first != null)
            {
                used.Add(first);
                return first;
            }
        }
        return null;
    }

    /// <summary>在已下载视频目录中查找与缓存组等长的完整 webm（排除“缓存拼接”子目录产物），用于哈希对比。</summary>
    public static string? FindReferenceFile(string videoDir, long groupBytes)
    {
        if (!Directory.Exists(videoDir) || groupBytes <= 0) return null;
        return Directory.GetFiles(videoDir, "*.webm", SearchOption.TopDirectoryOnly)
            .Where(f => !Path.GetFileName(f).Contains("缓存拼接", StringComparison.Ordinal))
            .FirstOrDefault(f => new FileInfo(f).Length == groupBytes);
    }

    /// <summary>按顺序把分片流式拼接为目标文件；校验 EBML 头。目标已存在且等长则跳过，不等长则另存“_缓存拼接”，绝不覆盖完整下载。</summary>
    public static string AssembleToFile(VideoChunkGroup g, string targetPath, Action<string> log, CancellationToken ct)
    {
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string part = targetPath + ".assemble.tmp";
        long written = 0;

        using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            foreach (string f in g.Files)
            {
                ct.ThrowIfCancellationRequested();
                using var src = new FileStream(f, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                src.CopyTo(dst, 81920);
                written += new FileInfo(f).Length;
            }
        }

        byte[] head = new byte[4];
        using (var fs = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            int n = fs.Read(head, 0, 4);
            if (n < 4 || !IsWebmHead(head))
            {
                TryDelete(part);
                throw new InvalidDataException("拼接结果缺少 WebM/EBML 文件头，分片可能不完整或归属错误。");
            }
        }

        if (File.Exists(targetPath))
        {
            long existLen = new FileInfo(targetPath).Length;
            if (existLen == written)
            {
                TryDelete(part);
                log($"目标已存在且大小一致，跳过拼接：{Path.GetFileName(targetPath)}");
                return targetPath;
            }

            string baseName = Path.GetFileNameWithoutExtension(targetPath);
            string ext = Path.GetExtension(targetPath);
            string alt = Path.Combine(dir!, baseName + "_缓存拼接" + ext);
            int k = 1;
            while (File.Exists(alt))
            {
                alt = Path.Combine(dir!, $"{baseName}_缓存拼接_{k}{ext}");
                k++;
            }
            File.Move(part, alt);
            log($"目标已存在但大小不同，拼接结果另存为：{Path.GetFileName(alt)}");
            return alt;
        }

        File.Move(part, targetPath);
        log($"已由 {g.Files.Count} 个缓存分片拼接生成：{Path.GetFileName(targetPath)}（{written / 1024.0 / 1024.0:F2} MiB）。");
        return targetPath;
    }

    public static string Sha256File(string path)
    {
        using var sha = SHA256.Create();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    private static byte[] ReadHead(string path, int count)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var b = new byte[count];
            int n = fs.Read(b, 0, count);
            if (n < count) Array.Resize(ref b, n);
            return b;
        }
        catch
        {
            return Array.Empty<byte>();
        }
    }

    private static int TryGetSeq(string fileName)
    {
        // f_00002a 的编号是 6 位十六进制（a-f 也是合法编号），必须按 16 进制解析；
        // 旧实现只保留十进制数字，会把 f_00002a 错当成 2，导致排序错乱并漏掉 a-f 编号的块。
        string name = Path.GetFileNameWithoutExtension(fileName);
        var m = System.Text.RegularExpressions.Regex.Match(name, @"^f_([0-9a-fA-F]+)$");
        if (!m.Success) return -1;
        return Convert.ToInt32(m.Groups[1].Value, 16);
    }

    private static void TryDelete(string p)
    {
        try { if (File.Exists(p)) File.Delete(p); } catch { /* 忽略 */ }
    }
}
