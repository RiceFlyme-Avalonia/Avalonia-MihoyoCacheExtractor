using System.Net.Http;

namespace MihoyoCacheExtractor;

public sealed class VideoItemResult
{
    public string Url { get; set; } = "";
    public string FileName { get; set; } = "";
    public string TargetPath { get; set; } = "";
    public long Bytes { get; set; }
    public string Status { get; set; } = "";
    public string Error { get; set; } = "";
}

public sealed class VideoProgress
{
    public int Index;
    public int Count;
    public string FileName = "";
    public long ReadBytes;
    public long TotalBytes;
    public string Phase = "";

    /// <summary>非空表示这是该文件的终态进度（校验完成/拼接完成/失败），UI 直接采用该最终状态，不再被进行中阶段覆盖。</summary>
    public string? FinalStatus;
}

public sealed class VideoDownloadResult
{
    public List<VideoItemResult> Items { get; } = new();
    public string VideoDir { get; set; } = "";
    public int Downloaded;
    public int SkippedExists;
    public int Assembled;
    public int Verified;
    public int Failed;
}

/// <summary>
/// 顺序下载 webm 直链：带 UA/Referer、断点大小校验、WebM 文件头校验，单文件失败不影响其余。
/// 下载成功后可用本地缓存分片拼接并做 SHA256 对比；网络不可用/下载失败时用缓存分片离线拼接还原。
/// </summary>
public static class VideoDownloadService
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = true };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Referrer = new Uri("https://launcher.mihoyo.com/");
        client.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        return client;
    }

    public static string FileNameFromUrl(string url)
    {
        string name;
        try
        {
            var u = new Uri(url);
            name = Path.GetFileName(u.AbsolutePath);
        }
        catch
        {
            name = "";
        }

        if (string.IsNullOrWhiteSpace(name))
            name = "video_" + Guid.NewGuid().ToString("N")[..8] + ".webm";

        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');

        if (!name.EndsWith(".webm", StringComparison.OrdinalIgnoreCase))
            name += ".webm";
        return name;
    }

    public static async Task<VideoDownloadResult> DownloadAllAsync(
        IList<string> urls, string outputRoot, int timeoutSec,
        Action<string> log, Action<VideoProgress>? onProgress, CancellationToken ct,
        string? cacheDataDir = null, bool assembleFallback = true)
    {
        var result = new VideoDownloadResult();
        string dir = Path.Combine(outputRoot, "视频");
        Directory.CreateDirectory(dir);
        result.VideoDir = dir;

        // 预先扫描本地 webm 分片组，用于下载后对比与失败离线还原。
        var groups = string.IsNullOrWhiteSpace(cacheDataDir)
            ? new List<VideoChunkGroup>()
            : VideoCacheAssembler.Scan(cacheDataDir, log);
        var usedGroups = new HashSet<VideoChunkGroup>();

        for (int i = 0; i < urls.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string url = urls[i];
            string fileName = FileNameFromUrl(url);
            string target = Path.Combine(dir, fileName);

            var item = new VideoItemResult
            {
                Url = url,
                FileName = fileName,
                TargetPath = target
            };
            result.Items.Add(item);

            var attempt = await TryDownloadOneAsync(
                url, target, fileName, i, urls.Count, timeoutSec, log, onProgress, ct);

            if (attempt.Ok)
            {
                item.Bytes = attempt.Bytes;
                if (attempt.Skipped)
                {
                    result.SkippedExists++;
                    item.Status = "已存在且大小一致，跳过下载";
                }
                else
                {
                    result.Downloaded++;
                    item.Status = "已下载";
                }

                if (groups.Count > 0)
                {
                    long fullBytes = attempt.Total ?? attempt.Bytes;
                    var exact = VideoCacheAssembler.FindGroupForUrl(
                        i, urls, fullBytes, groups, usedGroups, false);
                    if (exact != null)
                    {
                        VerifyGroup(exact, target, item, result, log, onProgress, fileName);
                    }
                    else
                    {
                        // 没有等长组：按顺序取一个疑似候选，仅用于提示缓存不完整，不做哈希对比。
                        var candidate = VideoCacheAssembler.FindGroupForUrl(
                            i, urls, null, groups, usedGroups, true);
                        if (candidate != null && fullBytes > candidate.TotalBytes)
                        {
                            long missing = fullBytes - candidate.TotalBytes;
                            item.Status += $"；本地缓存分片不完整（{candidate.TotalBytes:N0}/{fullBytes:N0} 字节，缺 {missing:N0}），跳过哈希对比";
                            log($"  分片对比跳过：缓存块序列 {candidate.TotalBytes:N0} 字节，完整文件 {fullBytes:N0} 字节，缺 {missing:N0} 字节（缓存可能未播全）。");
                        }
                    }
                }
            }
            else
            {
                // 下载失败：优先用本地缓存分片拼接还原（无网/CDN 失败场景）。
                VideoChunkGroup? g = null;
                if (assembleFallback && groups.Count > 0)
                {
                    g = VideoCacheAssembler.FindGroupForUrl(
                        i, urls, attempt.Total, groups, usedGroups, true);
                }

                if (g != null)
                {
                    try
                    {
                        onProgress?.Invoke(new VideoProgress
                        {
                            Index = i, Count = urls.Count, FileName = fileName, Phase = "拼接中"
                        });
                        log($"  下载失败，尝试用 {g.Files.Count} 个本地缓存分片拼接还原…");

                        string assembleDir = Path.Combine(dir, "缓存拼接");
                        Directory.CreateDirectory(assembleDir);

                        bool sizeKnown = attempt.Total is > 0;
                        bool sizeMatch = sizeKnown && g.TotalBytes == attempt.Total!.Value;
                        string outName = sizeMatch
                            ? fileName
                            : Path.GetFileNameWithoutExtension(fileName) + "_缓存拼接_不完整.webm";
                        string assembleTarget = Path.Combine(assembleDir, outName);

                        string assembled = VideoCacheAssembler.AssembleToFile(g, assembleTarget, log, ct);
                        long ab = new FileInfo(assembled).Length;
                        item.Bytes = ab;
                        item.TargetPath = assembled;

                        string warn;
                        if (sizeKnown && !sizeMatch)
                        {
                            long missing = attempt.Total!.Value - g.TotalBytes;
                            warn = $"；缓存不完整（{g.TotalBytes:N0}/{attempt.Total:N0} 字节，缺 {missing:N0}），拼接文件可能无法完整播放";
                        }
                        else if (!sizeKnown)
                        {
                            warn = "；无网络无法核对大小，缓存完整性未知，可能不完整";
                        }
                        else
                        {
                            warn = "，大小与完整文件一致";
                        }
                        item.Status = $"下载失败，已用 {g.Files.Count} 个缓存分片拼接还原{warn}";
                        result.Assembled++;

                        onProgress?.Invoke(new VideoProgress
                        {
                            Index = i, Count = urls.Count, FileName = fileName,
                            ReadBytes = ab, TotalBytes = ab, Phase = "完成",
                            FinalStatus = item.Status
                        });
                        log($"  拼接还原完成：{Path.GetFileName(assembled)}（{ab / 1024.0 / 1024.0:F2} MiB）{warn}。");
                    }
                    catch (Exception aex)
                    {
                        result.Failed++;
                        item.Status = "失败：下载失败且缓存拼接失败：" + aex.Message;
                        item.Error = (attempt.Error ?? "") + " | 拼接：" + aex.Message;
                        onProgress?.Invoke(new VideoProgress
                        {
                            Index = i, Count = urls.Count, FileName = fileName, Phase = "失败",
                            FinalStatus = item.Status
                        });
                        log($"  缓存拼接也失败：{aex.Message}");
                    }
                }
                else
                {
                    result.Failed++;
                    item.Status = "失败：" + (attempt.Error ?? "未知错误");
                    item.Error = attempt.Error ?? "";
                    onProgress?.Invoke(new VideoProgress
                    {
                        Index = i, Count = urls.Count, FileName = fileName, Phase = "失败",
                        FinalStatus = item.Status
                    });
                    log($"  下载失败，且没有可用于还原的缓存分片：{fileName} —— {attempt.Error}");
                }
            }
        }

        log($"视频处理结束：新下载 {result.Downloaded}，已存在跳过 {result.SkippedExists}，" +
            $"分片拼接还原 {result.Assembled}，分片校验一致 {result.Verified}，失败 {result.Failed}。目录：{dir}");
        return result;
    }

    /// <summary>下载成功后，把对应分片组拼到临时文件并与下载文件比对 SHA256；比对后删除临时文件，不保留副本。</summary>
    private static void VerifyGroup(
        VideoChunkGroup g, string target, VideoItemResult item, VideoDownloadResult result,
        Action<string> log, Action<VideoProgress>? onProgress, string fileName)
    {
        string? tmp = null;
        try
        {
            onProgress?.Invoke(new VideoProgress { FileName = fileName, Phase = "校验中" });
            tmp = Path.Combine(Path.GetTempPath(), "mihoyo_verify_" + Guid.NewGuid().ToString("N") + ".webm");
            VideoCacheAssembler.AssembleToFile(g, tmp, _ => { }, CancellationToken.None);

            string hashDownload = VideoCacheAssembler.Sha256File(target);
            string hashAssembled = VideoCacheAssembler.Sha256File(tmp);

            if (string.Equals(hashDownload, hashAssembled, StringComparison.OrdinalIgnoreCase))
            {
                result.Verified++;
                item.Status += "；缓存分片拼接校验一致";
                log($"  分片对比：{g.Files.Count} 个缓存块拼接结果与下载文件 SHA256 完全一致。");
            }
            else
            {
                item.Status += "；分片拼接与下载文件不一致";
                log("  警告：缓存分片拼接结果与下载文件哈希不一致（分片可能不完整或归属不同），以下载文件为准。");
            }
        }
        catch (Exception ex)
        {
            log("  分片对比跳过：" + ex.Message);
            if (!item.Status.Contains("校验", StringComparison.Ordinal))
                item.Status += "；缓存校验跳过（" + ex.Message + "）";
        }
        finally
        {
            if (tmp != null)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 忽略 */ }
            }
        }

        // 无论一致/不一致/异常，都发一个携带最终状态的终态进度，避免 UI 停在“正在比对”。
        onProgress?.Invoke(new VideoProgress
        {
            FileName = fileName,
            Phase = "校验完成",
            FinalStatus = item.Status
        });
    }

    private sealed class DownloadAttempt
    {
        public bool Ok;
        public bool Skipped;
        public long Bytes;
        public long? Total;
        public string? Error;
    }

    private static async Task<DownloadAttempt> TryDownloadOneAsync(
        string url, string target, string fileName, int index, int count,
        int timeoutSec, Action<string> log, Action<VideoProgress>? onProgress, CancellationToken ct)
    {
        var attempt = new DownloadAttempt();
        using var perCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        perCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(30, timeoutSec)));

        try
        {
            onProgress?.Invoke(new VideoProgress
            {
                Index = index, Count = count, FileName = fileName, Phase = "连接中"
            });
            log($"[{index + 1}/{count}] 下载 {fileName} …");

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, perCts.Token)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new HttpRequestException($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");

            long? total = resp.Content.Headers.ContentLength;
            attempt.Total = total;
            long existLen = File.Exists(target) ? new FileInfo(target).Length : -1;

            if (total is > 0 && existLen == total.Value)
            {
                attempt.Ok = true;
                attempt.Skipped = true;
                attempt.Bytes = total.Value;
                onProgress?.Invoke(new VideoProgress
                {
                    Index = index, Count = count, FileName = fileName,
                    ReadBytes = total.Value, TotalBytes = total.Value, Phase = "跳过"
                });
                log($"  已存在（{total.Value / 1024.0 / 1024.0:F2} MiB），跳过。");
                return attempt;
            }

            string part = target + ".part";
            long read = 0;
            long lastReport = 0;

            using (var src = await resp.Content.ReadAsStreamAsync(perCts.Token).ConfigureAwait(false))
            using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                int n;
                while ((n = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), perCts.Token).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, n), perCts.Token).ConfigureAwait(false);
                    read += n;

                    if (read - lastReport >= 1024 * 1024 || (total is > 0 && read == total.Value))
                    {
                        lastReport = read;
                        onProgress?.Invoke(new VideoProgress
                        {
                            Index = index, Count = count, FileName = fileName,
                            ReadBytes = read, TotalBytes = total ?? 0, Phase = "下载中"
                        });
                    }
                }
            }

            long partLen = new FileInfo(part).Length;
            if (total is > 0 && partLen != total.Value)
                throw new IOException($"下载不完整：期望 {total.Value} 字节，实际 {partLen} 字节。");

            // 校验 WebM/EBML 文件头，避免把错误页/HTML 当成视频保存。
            byte[] head = new byte[4];
            using (var fs = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                int hr = fs.Read(head, 0, 4);
                if (hr < 4 || head[0] != 0x1A || head[1] != 0x45 || head[2] != 0xDF || head[3] != 0xA3)
                {
                    try { File.Delete(part); } catch { /* 忽略 */ }
                    throw new InvalidDataException("下载内容不是有效的 WebM 视频（文件头不符，可能是错误页面）。");
                }
            }

            if (File.Exists(target)) File.Delete(target);
            File.Move(part, target);

            attempt.Ok = true;
            attempt.Bytes = partLen;
            onProgress?.Invoke(new VideoProgress
            {
                Index = index, Count = count, FileName = fileName,
                ReadBytes = partLen, TotalBytes = total ?? partLen, Phase = "完成"
            });
            log($"  完成：{fileName}（{partLen / 1024.0 / 1024.0:F2} MiB）。");
            return attempt;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            attempt.Ok = false;
            attempt.Error = ex.Message;
            return attempt;
        }
    }
}
