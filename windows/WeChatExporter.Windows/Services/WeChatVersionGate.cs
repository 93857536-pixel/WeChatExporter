using System.Diagnostics;
using System.Text.RegularExpressions;

namespace WeChatExporter.Services;

/// <summary>
/// 微信版本探测与支持矩阵（#49）：Windows 版微信 4.2.x 起解密所需材料不再可从进程内存读取
/// （issue #46，4.2.1.9 实机模式 C/D 均 0 命中），此前用户在「准备数据」/「加载会话」阶段
/// 只会卡在 30% 干等 300 秒 sessions 超时。这里在调用 wx-cli 之前先行识别并给出明确结论。
///
/// 探测失败（微信未运行 / 读不到进程版本资源）一律返回 null → 调用方 fail-open 按原流程继续，
/// 不能因探测本身的问题挡住 4.1.x 及更早版本的用户。
/// </summary>
public static class WeChatVersionGate
{
    /// <summary>Windows 版微信 4.2.x 起暂不支持自动解密（#46）。</summary>
    public const string IssueHint = "GitHub issue #46";

    /// <summary>
    /// 返回「当前微信版本不受支持」的用户可读消息；版本可接受或无法探测时返回 null。
    /// 调用方把它连同原始日志一起抛出/记录即可（消息不含「数据目录」/「db_dir」/「密钥」，
    /// 避免触发 MainViewModel 的手动选目录对话框与重复重扫提示）。
    /// </summary>
    public static string? DetectUnsupported(Action<string>? log = null)
    {
        var version = DetectRunningVersion(log);
        if (version is null || !IsUnsupported(version)) return null;
        return BuildUnsupportedMessage(version);
    }

    public static string BuildUnsupportedMessage(string version) =>
        $"检测到微信 {version}。当前 Windows 版 WeChatExporter 暂不支持微信 4.2.x 的本地数据库解密"
        + $"（微信 4.2 起解密所需材料不再驻留进程内存，见 {IssueHint}）。\n"
        + "建议：1) 将微信降级到 4.1.x 版本，重新登录后再点「准备数据」；"
        + "2) 或改用 macOS 版 WeChatExporter 导出。";

    /// <summary>4.2.x 及以上视为暂不支持；3.x / 4.0 / 4.1 均放行。无法解析时 fail-open（false）。</summary>
    public static bool IsUnsupported(string? versionText)
    {
        if (!TryParseVersion(versionText, out var v)) return false;
        if (v.Major > 4) return true;
        return v.Major == 4 && v.Minor >= 2;
    }

    /// <summary>解析 "4.2.1.11" / "4.2.1.11 (123)" 之类文本的前四段数字；失败返回 false。</summary>
    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0);
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = Regex.Match(text, @"(\d+)\.(\d+)(?:\.(\d+))?(?:\.(\d+))?");
        if (!m.Success) return false;
        int Get(int i) => m.Groups[i].Success ? int.Parse(m.Groups[i].Value) : 0;
        version = new Version(Get(1), Get(2), Get(3), Get(4));
        return true;
    }

    /// <summary>
    /// 从运行中的微信进程（4.x = Weixin，3.x = WeChat，多开取工作集最大实例）读取文件版本；
    /// 未运行或读取失败返回 null（fail-open）。不需要微信登录，只看进程版本资源。
    /// </summary>
    public static string? DetectRunningVersion(Action<string>? log = null)
    {
        foreach (var processName in new[] { "Weixin", "WeChat" })
        {
            Process[] processes;
            try { processes = Process.GetProcessesByName(processName); }
            catch { continue; }

            foreach (var p in processes.OrderByDescending(SafeWorkingSet))
            {
                using (p)
                {
                    try
                    {
                        var path = p.MainModule?.FileName;
                        if (string.IsNullOrEmpty(path)) continue;
                        var info = FileVersionInfo.GetVersionInfo(path);
                        var raw = info.FileVersion ?? info.ProductVersion;
                        if (TryParseVersion(raw, out _))
                            return raw!.Trim();
                    }
                    catch
                    {
                        // 未以管理员运行时读 MainModule 会抛 / 进程已退出：继续试下一个
                    }
                }
            }
        }
        return null;
    }

    private static long SafeWorkingSet(Process p)
    {
        try { return p.WorkingSet64; }
        catch { return 0; }
    }
}
