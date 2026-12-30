using Avalonia.Input.Platform;
using Microsoft.Win32;

namespace MihoyoCacheExtractor;

/// <summary>
/// 剪贴板历史（Win+V）启用与“逐条复制”。
/// 注册表开关与 WinForms 版一致；逐条写入改走 Avalonia 异步剪贴板（须在 UI 线程调用），
/// 每条之间留出间隔，使 Windows 剪贴板历史服务能记录每一条。
/// </summary>
public static class ClipboardHistory
{
    private const string ClipboardKeyPath = @"Software\Microsoft\Clipboard";
    private const string EnableValueName = "EnableClipboardHistory";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ClipboardKeyPath);
            if (key?.GetValue(EnableValueName) is int v)
                return v == 1;
        }
        catch
        {
            /* 注册表不可读时按未启用处理 */
        }
        return false;
    }

    /// <summary>若剪贴板历史未启用，则写入 HKCU 注册表启用；返回是否为本次新启用。</summary>
    public static bool EnsureEnabled(Action<string> log)
    {
        if (IsEnabled()) return false;

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(ClipboardKeyPath, writable: true);
            key?.SetValue(EnableValueName, 1, RegistryValueKind.DWord);
            log("已自动启用 Windows 剪贴板历史记录（Win+V）。");
            return true;
        }
        catch (Exception ex)
        {
            log("自动启用剪贴板历史失败，可在“设置 → 系统 → 剪贴板”手动开启：" + ex.Message);
            return false;
        }
    }

    /// <summary>在 UI 线程逐条复制，每条间隔以被剪贴板历史捕获；返回成功条数。</summary>
    public static async Task<int> CopyLinesAsync(
        IClipboard? clipboard, IList<string> lines, Action<string> log,
        CancellationToken ct, int intervalMs = 350)
    {
        if (clipboard == null)
            throw new InvalidOperationException("当前界面环境不支持系统剪贴板。");

        int ok = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string text = lines[i];
            bool placed = false;

            // 剪贴板可能被其他进程短暂占用，内置重试，避免单条失败中断全部复制。
            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    await clipboard.SetTextAsync(text);
                    placed = true;
                    break;
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    if (attempt < 9)
                        await Task.Delay(120, ct);
                }
            }

            if (placed) ok++;
            else log($"第 {i + 1} 条链接复制失败（剪贴板被占用）。");

            if (i < lines.Count - 1)
                await Task.Delay(intervalMs, ct);
        }

        return ok;
    }
}
