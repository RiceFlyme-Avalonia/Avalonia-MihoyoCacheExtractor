using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace MihoyoCacheExtractor;

/// <summary>一次提取的结果：去重后的 URL 列表 + 原始 .webm 命中次数。</summary>
public sealed class ExtractResult
{
    public List<string> Urls { get; } = new();
    public int WebmOccurrences;
    public int UniqueCount => Urls.Count;
}

/// <summary>字节扫描、占用重试、启动器进程控制与默认浏览器打开。全部为可单测的纯逻辑/系统调用。</summary>
public static class CacheService
{
    private const int MaxUrlLength = 4096;
    private const string Suffix = ".webm";

    /// <summary>
    /// 以 .webm 为锚点，在其前方窗口内反向寻找指定前缀，截取“前缀起点 → .webm 结尾”的完整 URL。
    /// 用 Latin1 把字节 1:1 映射为字符串以保证字符索引等于字节偏移，最终片段按 UTF-8 解码。
    /// 严格要求前缀与 .webm 之间是连续的 ASCII 可打印 URL 字符，从而排除 video/webm 类型串与缓存索引二进制。
    /// </summary>
    public static ExtractResult Extract(byte[] data, string prefix)
    {
        var result = new ExtractResult();
        var latin1 = Encoding.GetEncoding("ISO-8859-1");
        string text = latin1.GetString(data);
        var cmp = StringComparison.OrdinalIgnoreCase;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int searchFrom = 0;
        while (true)
        {
            int w = text.IndexOf(Suffix, searchFrom, cmp);
            if (w < 0) break;
            result.WebmOccurrences++;
            searchFrom = w + Suffix.Length;

            int p = text.LastIndexOf(prefix, w, cmp);
            if (p < 0 || (w - p) > MaxUrlLength) continue;

            int end = w + Suffix.Length;
            bool valid = true;
            for (int k = p; k < end; k++)
            {
                char c = text[k];
                // 仅接受 ASCII 可打印字符，且排除引号/尖括号/反斜杠等 URL 边界与转义符。
                if (c < 0x21 || c > 0x7E || c == '"' || c == '<' || c == '>' || c == '\\')
                {
                    valid = false;
                    break;
                }
            }
            if (!valid) continue;

            string url = Encoding.UTF8.GetString(data, p, end - p);
            if (seen.Add(url)) result.Urls.Add(url);
        }

        return result;
    }

    /// <summary>
    /// 以共享读写方式读取缓存；仅当遇到共享/锁定冲突（文件被独占）时，才按选项退出米哈游启动器并等待释放后重试。
    /// 其他 IO 错误（不存在、权限、磁盘）直接抛出，不误杀进程。
    /// </summary>
    public static byte[] ReadWithLockRetry(string path, bool killLauncher, Action<string> log, CancellationToken ct)
    {
        const int maxAttempts = 4;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                using var ms = new MemoryStream();
                fs.CopyTo(ms);
                return ms.ToArray();
            }
            catch (IOException ex) when (IsSharingViolation(ex))
            {
                log($"缓存文件被其他进程独占（共享冲突），第 {attempt}/{maxAttempts} 次重试。");
                if (!killLauncher)
                    throw new InvalidOperationException("缓存文件被独占，且未启用“占用时自动退出米哈游启动器”。", ex);

                if (attempt == 1)
                {
                    log("正在退出米哈游启动器（先优雅关闭，必要时结束进程树）…");
                    LauncherControl.CloseLaunchers(log);
                }
                else
                {
                    LauncherControl.KillLaunchers(log);
                }

                if (WaitForAvailable(path, TimeSpan.FromSeconds(10), ct))
                {
                    log("文件已释放，重新读取。");
                    continue;
                }

                log("等待文件释放超时，再强制结束一次启动器。");
                LauncherControl.KillLaunchers(log);
                if (WaitForAvailable(path, TimeSpan.FromSeconds(8), ct)) continue;

                throw new IOException("已尝试退出米哈游启动器，但缓存文件仍被占用，请手动关闭启动器后重试。", ex);
            }
        }
        throw new IOException("读取缓存文件失败。");
    }

    private static bool IsSharingViolation(IOException ex)
    {
        int code = ex.HResult & 0xFFFF;
        // ERROR_SHARING_VIOLATION=32，ERROR_LOCK_VIOLATION=33
        return code == 32 || code == 33;
    }

    private static bool WaitForAvailable(string path, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                return true;
            }
            catch (IOException)
            {
                Thread.Sleep(500);
            }
        }
        return false;
    }
}

/// <summary>米哈游启动器进程识别与退出。只处理启动器，绝不触碰游戏本体进程。</summary>
public static class LauncherControl
{
    // 米哈游启动器专属进程名（无歧义）。实测新版为 launcher-x64.exe。
    private static readonly string[] SpecificNames =
        { "launcher-x64", "HYP", "mhypbase", "HoYoPlay", "HoYoPlayLauncher" };

    public static List<Process> FindLaunchers()
    {
        var list = new List<Process>();
        var ids = new HashSet<int>();

        foreach (var name in SpecificNames)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                if (ids.Add(p.Id)) list.Add(p);
            }
        }

        // 旧版通用名 launcher.exe 仅在可读取路径且位于 miHoYo\HYP 目录时才纳入，避免误杀其他同名程序。
        foreach (var p in Process.GetProcessesByName("launcher"))
        {
            if (ids.Contains(p.Id)) continue;
            string? path = null;
            try { path = p.MainModule?.FileName; }
            catch { /* 权限不足无法读取路径 */ }

            if (!string.IsNullOrEmpty(path) &&
                (path.Contains(@"\miHoYo\", StringComparison.OrdinalIgnoreCase) ||
                 path.Contains(@"\HYP\", StringComparison.OrdinalIgnoreCase)))
            {
                if (ids.Add(p.Id)) list.Add(p);
            }
        }

        return list;
    }

    /// <summary>先向主窗口发关闭消息（等同点关闭），超时再强杀进程树。</summary>
    public static void CloseLaunchers(Action<string> log)
    {
        var procs = FindLaunchers();
        if (procs.Count == 0)
        {
            log("未发现正在运行的米哈游启动器进程。");
            return;
        }

        foreach (var p in procs)
        {
            try { if (p.MainWindowHandle != IntPtr.Zero) p.CloseMainWindow(); }
            catch { /* 忽略单个进程的关闭异常 */ }
        }

        if (WaitAllExit(procs, 5000))
        {
            log("米哈游启动器已正常退出。");
            return;
        }

        KillLaunchers(log);
    }

    public static void KillLaunchers(Action<string> log)
    {
        var procs = FindLaunchers();
        if (procs.Count == 0)
        {
            log("没有需要结束的米哈游启动器进程。");
            return;
        }

        foreach (var p in procs)
        {
            try
            {
                p.Kill(entireProcessTree: true);
                log($"已结束进程 {p.ProcessName} (PID {p.Id})。");
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                log($"结束 {p.ProcessName} (PID {p.Id}) 失败：{ex.Message}。若启动器以管理员身份运行，请用管理员身份重启本工具。");
            }
        }

        WaitAllExit(procs, 4000);
    }

    private static bool WaitAllExit(List<Process> procs, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            bool any = false;
            foreach (var p in procs)
            {
                try { if (!p.HasExited) any = true; }
                catch { /* 进程已退出 */ }
            }
            if (!any) return true;
            Thread.Sleep(300);
        }
        return false;
    }
}
