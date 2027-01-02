using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using WeChatExporter.Models;

namespace WeChatExporter.Services;

/// <summary>
/// 调用内置或系统 wx-cli 完成密钥提取、解密与导出。
/// </summary>
public sealed class WxCliService
{
    // 各命令超时（秒）：wx-cli 对部分微信版本可能挂起（#35），超时后自动 kill 进程，
    // 抛出的异常会触发应用层数据目录检测 + 内存密钥提取兜底，避免界面卡死在准备阶段。
    private const int InitTimeoutSeconds = 240;      // init / init --force（扫描密钥 + 解密数据库）
    private const int SessionsTimeoutSeconds = 300;  // sessions --json -n 999999
    private const int ProbeTimeoutSeconds = 120;     // 缓存密钥可用性探测（sessions --json -n 1）
    private const int ExportTimeoutSeconds = 600;    // export --limit 999999（超大聊天记录）

    // wx.exe（闭源）内部 daemon 启动失败标记：wx-cli 每次执行命令前自动拉起 wx-daemon 子进程，
    // N 秒内连不上 named pipe \\.\pipe\wx-cli-daemon 即报「启动超时」并退出（残留 pid / 杀软拦截 / 预热慢）。
    private const string DaemonStartTimeoutMarker = "wx-daemon 启动超时";
    private const string DaemonStartFailedMarker = "无法启动 daemon 进程";

    // 解密失败标记：wx.exe（闭源）在 sessions / export 等命令里解不开数据库时输出
    // 「错误: 无法解密 <db>」（如 session/session.db、sns/sns.db）并以非 0 退出。
    // 典型场景：微信升级 / 重装 / 换号后 rawKey 轮换，all_keys.json 里的旧密钥与数据库不匹配（#38）。
    private const string DecryptFailureMarker = "无法解密";

    /// <summary>判断 wx-cli 输出/异常消息是否表示「数据库无法解密」（密钥与数据库不匹配）。</summary>
    private static bool IsDecryptFailure(string output) =>
        output.Contains(DecryptFailureMarker, StringComparison.Ordinal)
        || output.Contains("failed to decrypt", StringComparison.OrdinalIgnoreCase)
        || output.Contains("cannot decrypt", StringComparison.OrdinalIgnoreCase)
        || output.Contains("decrypt failed", StringComparison.OrdinalIgnoreCase);

    // daemon status 输出为中文（"wx-daemon 运行中 (PID x)" / "wx-daemon 未运行"），
    // 旧代码用 Contains("ready"/"running") 对真实输出永远为 false，导致每次强制 init --force。
    private static bool IsDaemonRunning(string status) =>
        status.Contains("运行中", StringComparison.Ordinal)
        || status.Contains("ready", StringComparison.OrdinalIgnoreCase)
        || status.Contains("running", StringComparison.OrdinalIgnoreCase);

    public string ExecutablePath { get; }
    public bool IsBundled { get; }

    private WxCliService(string executablePath, bool isBundled)
    {
        ExecutablePath = executablePath;
        IsBundled = isBundled;
    }

    public static WxCliService? TryCreate()
    {
        var path = LocateExecutable();
        return path is null ? null : new WxCliService(path, IsBundledPath(path));
    }

    public static string? LocateExecutable()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "wx.exe");
        if (File.Exists(bundled))
            return bundled;

        var local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".local", "bin", "wx.exe");
        if (File.Exists(local))
            return local;

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), "wx.exe");
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static bool IsBundledPath(string path)
    {
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalized = Path.GetFullPath(path);
        return normalized.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<bool> IsPreparedForQueryAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(GetConfigPath()))
            return false;

        try
        {
            var status = await RunAsync(["daemon", "status"], 30, _ => { }, cancellationToken);
            return IsDaemonRunning(status);
        }
        catch
        {
            return false;
        }
    }

    public async Task PrepareDataAsync(
        Action<string> log,
        Action<LoadProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var tracker = new LoadProgressTracker();
        tracker.Reset();
        progress?.Invoke(tracker.Estimated("正在检查 wx-cli 环境…"));
        log("检查 wx-cli 环境…");

        var status = await RunAsync(["daemon", "status"], 30, log, cancellationToken);
        var needsInit = !IsDaemonRunning(status);

        // 读取已有 config.json 中的 db_dir，防止 init --force 覆盖用户自定义配置
        var configPath = GetConfigPath();
        string? savedDbDir = null;
        if (File.Exists(configPath))
        {
            try
            {
                var configJson = await File.ReadAllTextAsync(configPath, cancellationToken);
                using var configDoc = JsonDocument.Parse(configJson);
                if (configDoc.RootElement.TryGetProperty("db_dir", out var dbDirEl)
                    && dbDirEl.ValueKind == JsonValueKind.String)
                {
                    savedDbDir = dbDirEl.GetString();
                    if (!string.IsNullOrWhiteSpace(savedDbDir))
                        log($"检测到自定义数据目录：{savedDbDir}");
                }
            }
            catch
            {
                // 读取失败则忽略，继续使用默认流程
            }
        }

        using var tickCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ = RunProgressTicker(tickCts.Token, tracker, progress, "正在初始化数据…");

        try
        {
            if (needsInit || !File.Exists(configPath))
            {
                await InitFreshAsync(configPath, savedDbDir, log, progress, tracker, cancellationToken);
                // #42: 新初始化路径也必须校验密钥真实可用，否则 wx-cli 的「已初始化」假成功
                // 会让 PrepareDataAsync 直接跳到「数据准备完成」，随后 LoadSessionsAsync
                // 在 sessions 命令上挂满 300 秒超时，UI 冻在 30%。
                progress?.Invoke(tracker.Warmup("正在校验数据可用性…"));
                if (!await VerifyCacheReadableAsync(log, cancellationToken))
                {
                    // #42: 消息里避免出现「数据目录」/「db_dir」字样，
                    // MainViewModel 会据此误弹手动选择目录对话框（#38 经验）。
                    throw new InvalidOperationException(
                        "初始化完成但密钥校验失败（wx-cli 无法解密本地数据库）。\n"
                        + "常见原因：1) 微信版本过新，内置 wx-cli 未能从内存提取到有效密钥；"
                        + "2) 微信升级后密钥已轮换，已保存的密钥与数据库不匹配。\n"
                        + "建议：彻底退出微信 → 以管理员身份重新打开本程序 → 重新登录微信并同步聊天记录 → 再点击「准备数据」。"
                        + "若仍失败，请把上方完整日志反馈到 GitHub Issues。");
                }
            }
            else
            {
                log("使用已保存的密钥与缓存");
                progress?.Invoke(tracker.Warmup("正在同步本地缓存…"));
                var cachedOutput = await RunAsync(["init"], null, log, cancellationToken);

                var needFullReinit = false;
                if (HasZeroKeysExtracted(cachedOutput))
                {
                    // 缓存密钥失效（微信重装 / 升级 / 换号导致 rawKey 变化）：清除失效密钥后重新完整初始化（#33）
                    log("已保存的密钥已失效（wx-cli 提取到 0 个数据库密钥），正在重新初始化…");
                    needFullReinit = true;
                }
                else
                {
                    // #38：wx-cli 的 init 只要读到 config/all_keys.json 就报「已初始化」，
                    // 密钥与数据库不匹配时（微信升级后的密钥轮换）不会报错，直到 sessions/export
                    // 才失败并输出「错误: 无法解密 <db>」。旧代码在此形成死循环：用户点「准备数据」
                    // 每次都走缓存路径、永远不重扫密钥，界面反复提示"无法解密 session.db"。
                    // 因此这里补一次真实读取探测，确认缓存密钥确实能解开数据库。
                    progress?.Invoke(tracker.Warmup("正在校验缓存密钥…"));
                    log("正在校验缓存密钥是否可用…");
                    if (!await VerifyCacheReadableAsync(log, cancellationToken))
                    {
                        log("已保存的密钥无法解密数据库（微信升级 / 重装 / 换号会导致密钥轮换），正在重新扫描密钥…");
                        needFullReinit = true;
                    }
                }

                if (needFullReinit)
                {
                    try { await ClearSavedKeysAsync(configPath, log); }
                    catch (Exception ex) { log($"清除失效密钥失败：{ex.Message}"); }
                    await InitFreshAsync(configPath, savedDbDir, log, progress, tracker, cancellationToken);

                    // 重新初始化后再校验一次：仍解不开说明内置 wx-cli 无法处理该微信版本，
                    // 直接给出可操作的原因，而不是让用户在「准备数据 → 无法解密」之间反复空转（#38）。
                    progress?.Invoke(tracker.Warmup("正在复核缓存密钥…"));
                    if (!await VerifyCacheReadableAsync(log, cancellationToken))
                    {
                        throw new InvalidOperationException(
                            "已重新扫描密钥并重新初始化，但仍无法解密微信数据库。常见原因："
                            + "1) 微信版本过新，内置 wx-cli 暂不支持（请更新 WeChatExporter 或等待适配）；"
                            + "2) 微信未登录或未保持运行（无法从内存读取密钥）；"
                            + "3) 未以管理员身份运行本程序（无法读取微信进程内存）。"
                            + "排查后可点击「准备数据」重试，或把上方完整日志反馈到 GitHub Issues。");
                    }
                }
            }

            progress?.Invoke(tracker.Complete("数据准备完成"));
            log("数据准备完成");
        }
        finally
        {
            tickCts.Cancel();
        }
    }

    /// <summary>
    /// 完整初始化流程（init --force 等）。
    /// #33：wx-cli 在「提取到 0 个数据库密钥」时仍返回退出码 0（误判成功），
    /// 此处解析其输出并拦截，转应用层数据目录检测 + 密钥提取兜底（#31 / #32）。
    /// </summary>
    private async Task InitFreshAsync(string configPath, string? savedDbDir, Action<string> log,
        Action<LoadProgressUpdate>? progress, LoadProgressTracker tracker, CancellationToken cancellationToken)
    {
        progress?.Invoke(tracker.Warmup("正在初始化（扫描密钥并解密数据库）…"));
        log("正在初始化（扫描密钥并解密数据库，约 1-3 分钟）…");
        log("提示：若失败，请以管理员身份重新打开本程序。");
        try
        {
            var output = await RunAsync(["init", "--force"], InitTimeoutSeconds, log, cancellationToken);
            ThrowIfInitFailedToExtractKeys(output);
        }
        catch (Exception ex)
        {
            // init --force 失败或误报成功：先应用层自动检测数据目录（#31），再尝试应用层提取密钥（#32/#33，兼容微信 4.1.12+）
            log($"init --force 失败：{ex.Message}");

            var dataDir = savedDbDir;
            if (string.IsNullOrWhiteSpace(dataDir) || !Directory.Exists(dataDir))
            {
                log("正在自动检测微信数据目录…");
                progress?.Invoke(tracker.Warmup("正在自动检测微信数据目录…"));
                // #39：全盘扫描（深度 ≤3）是同步重 IO，直接跑在 UI 线程会冻结窗口。下沉线程池。
                dataDir = await Task.Run(() => DetectWeChatDataDir(log), cancellationToken);
            }

            if (!string.IsNullOrWhiteSpace(dataDir) && Directory.Exists(dataDir))
            {
                log($"使用数据目录：{dataDir}");
                await WriteDataDirToConfigAsync(configPath, dataDir, log);
                try
                {
                    // #47：vendor wx.exe（clap）不支持 --data-dir（"unexpected argument '--data-dir'"），
                    // 数据目录只能经 config.json 的 db_dir 传递（上面 WriteDataDirToConfigAsync 已写入），此处直接 init --force。
                    progress?.Invoke(tracker.Warmup("正在使用数据目录重新初始化…"));
                    var output2 = await RunAsync(["init", "--force"], InitTimeoutSeconds, log, cancellationToken);
                    ThrowIfInitFailedToExtractKeys(output2);
                }
                catch (Exception ex2)
                {
                    log($"使用数据目录初始化失败：{ex2.Message}");
                    // 检测到目录但初始化仍失败（通常是密钥提取失败）→ 应用层密钥提取
                    var recovered = await TryRecoverKeyAsync(configPath, dataDir, log, progress, tracker, cancellationToken);
                    if (!recovered)
                    {
                        log("尝试不使用 --force 重新初始化…");
                        progress?.Invoke(tracker.Warmup("正在重新初始化…"));
                        var output3 = await RunAsync(["init"], InitTimeoutSeconds, log, cancellationToken);
                        ThrowIfInitFailedToExtractKeys(output3);
                    }
                }
            }
            else
            {
                log("未能自动检测到微信数据目录，尝试不使用 --force 重新初始化…");
                progress?.Invoke(tracker.Warmup("正在重新初始化…"));
                var output4 = await RunAsync(["init"], InitTimeoutSeconds, log, cancellationToken);
                ThrowIfInitFailedToExtractKeys(output4);
            }
        }

        // init --force 可能覆盖了 config.json，恢复用户自定义的 db_dir
        if (!string.IsNullOrWhiteSpace(savedDbDir) && File.Exists(configPath))
        {
            try { await RestoreDbDirToConfigAsync(configPath, savedDbDir, log); }
            catch (Exception ex) { log($"警告：恢复 db_dir 配置失败：{ex.Message}"); }
        }
    }

    /// <summary>清除已保存的密钥（删除 all_keys.json，并移除 config.json 中的 keys_file / your_wxid 字段）。</summary>
    private static async Task ClearSavedKeysAsync(string configPath, Action<string> log)
    {
        var keysFile = Path.Combine(Path.GetDirectoryName(configPath)!, "all_keys.json");
        if (File.Exists(keysFile))
        {
            File.Delete(keysFile);
            log($"已删除失效密钥文件：{keysFile}");
        }

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(configPath));
        var writer = new MemoryStream();
        using (var jsonWriter = new Utf8JsonWriter(writer, new JsonWriterOptions { Indented = true }))
        {
            jsonWriter.WriteStartObject();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.NameEquals("keys_file") || prop.NameEquals("your_wxid"))
                    continue;
                prop.WriteTo(jsonWriter);
            }
            jsonWriter.WriteEndObject();
        }
        await File.WriteAllBytesAsync(configPath, writer.ToArray());
        log("已清除 config.json 中的 keys_file / your_wxid");
    }

    /// <summary>
    /// 判断 wx-cli init 输出是否为「0 个密钥却返回成功」的误判（#33）。
    /// 匹配其输出中的 “成功提取 N 个数据库密钥”（旧版 wx-cli）/“成功保存 N 个数据库密钥”（wx-cli-again）；
    /// 输出不含该模式时不拦截（fail-open）。
    /// </summary>
    private static bool HasZeroKeysExtracted(string output)
    {
        var match = Regex.Match(output, @"成功(?:提取|保存)\s*(\d+)\s*个数据库密钥");
        return match.Success && int.Parse(match.Groups[1].Value) == 0;
    }

    /// <summary>wx-cli 误报成功（提取到 0 个密钥）时抛错，触发应用层兜底流程。</summary>
    private static void ThrowIfInitFailedToExtractKeys(string output)
    {
        if (!HasZeroKeysExtracted(output)) return;
        throw new InvalidOperationException(
            "wx-cli 返回成功但未提取到任何数据库密钥（0 个）。常见原因：未以管理员身份运行（无法读取微信进程内存）、微信未登录、或微信版本过新。正在切换应用层密钥提取兜底…");
    }

    /// <summary>
    /// 将用户自定义的 db_dir 写回 config.json（init --force 可能覆盖了它）。
    /// </summary>
    private static async Task RestoreDbDirToConfigAsync(string configPath, string dbDir, Action<string> log)
    {
        var configJson = await File.ReadAllTextAsync(configPath);
        using var doc = JsonDocument.Parse(configJson);
        var writer = new MemoryStream();
        using (var jsonWriter = new Utf8JsonWriter(writer, new JsonWriterOptions { Indented = true }))
        {
            jsonWriter.WriteStartObject();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.NameEquals("db_dir"))
                {
                    jsonWriter.WriteString("db_dir", dbDir);
                }
                else
                {
                    prop.WriteTo(jsonWriter);
                }
            }
            // 如果原 config 没有 db_dir 字段，追加它
            if (!doc.RootElement.TryGetProperty("db_dir", out _))
                jsonWriter.WriteString("db_dir", dbDir);
            jsonWriter.WriteEndObject();
        }
        await File.WriteAllBytesAsync(configPath, writer.ToArray());
        log($"已恢复自定义数据目录配置：{dbDir}");
    }

    /// <summary>UI 手动设置微信数据目录（写入 config.json 的 db_dir）。</summary>
    public async Task SetCustomDataDirAsync(string dbDir)
    {
        var configPath = GetConfigPath();
        await WriteDataDirToConfigAsync(configPath, dbDir, _ => { });
    }

    /// <summary>
    /// 自动检测微信 4.x 数据目录（返回含数据库的 db_storage 目录完整路径）。
    /// 依次检查：默认 Documents、OneDrive 重定向、注册表真实 Documents、微信旧版注册表、全盘扫描。
    /// </summary>
    public static string? DetectWeChatDataDir(Action<string>? log = null)
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // 1) 默认 Documents\xwechat_files
        roots.Add(Path.Combine(userProfile, "Documents", "xwechat_files"));
        // 2) OneDrive 重定向的 Documents
        foreach (var env in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
        {
            var od = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrWhiteSpace(od))
                roots.Add(Path.Combine(od, "Documents", "xwechat_files"));
        }
        // 3) 注册表 User Shell Folders\Personal（真实 Documents 路径，兼容 OneDrive 重定向）
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
            var personal = key?.GetValue("Personal") as string;
            if (!string.IsNullOrWhiteSpace(personal))
            {
                var expanded = Environment.ExpandEnvironmentVariables(personal);
                roots.Add(Path.Combine(expanded, "xwechat_files"));
            }
        }
        catch { /* 忽略注册表读取失败 */ }

        // 4) 微信旧版注册表 FileSavePath
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Tencent\WeChat");
            var savePath = key?.GetValue("FileSavePath") as string;
            if (!string.IsNullOrWhiteSpace(savePath))
            {
                var expanded = Environment.ExpandEnvironmentVariables(savePath);
                roots.Add(Path.Combine(expanded, "xwechat_files"));
                roots.Add(Path.Combine(expanded, "WeChat Files"));
            }
        }
        catch { /* 忽略 */ }

        // 5) 全盘扫描 xwechat_files（固定盘，深度 ≤ 3）
        try
        {
            foreach (var drive in DriveInfo.GetDrives()
                         .Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
            {
                foreach (var root in ScanForXwechatFiles(drive.RootDirectory.FullName, 0, 3))
                    roots.Add(root);
            }
        }
        catch { /* 忽略枚举失败 */ }

        var existing = roots.Where(Directory.Exists).ToList();
        if (existing.Count == 0)
        {
            log?.Invoke("常见位置与全盘扫描均未发现 xwechat_files 目录");
            return null;
        }

        // 在候选根目录下找账号目录（含 db_storage 且内有 .db），取最新
        string? best = null;
        var bestTime = DateTime.MinValue;
        foreach (var root in existing)
        {
            foreach (var accountDir in SafeEnumerateDirectories(root))
            {
                if (string.Equals(Path.GetFileName(accountDir), "all_users", StringComparison.OrdinalIgnoreCase))
                    continue;
                var dbStorage = Path.Combine(accountDir, "db_storage");
                if (!Directory.Exists(dbStorage)) continue;
                try
                {
                    if (!Directory.EnumerateFiles(dbStorage, "*.db", SearchOption.AllDirectories).Any())
                        continue;
                }
                catch { continue; }

                var t = Directory.GetLastWriteTime(accountDir);
                if (t > bestTime) { bestTime = t; best = dbStorage; }
            }
        }

        if (best is null)
        {
            log?.Invoke("找到 xwechat_files 目录，但未发现含数据库的账号目录");
            return null;
        }
        log?.Invoke($"检测到微信数据目录：{best}");
        return best;
    }

    /// <summary>
    /// 密钥提取失败时尝试应用层恢复（兼容微信 4.1.12+）：
    /// 内存扫描提取 rawKey → 写入 all_keys.json/config → 重试 init → 失败则应用层解密到缓存目录。
    /// 返回 true 表示已完成初始化。
    /// </summary>
    private async Task<bool> TryRecoverKeyAsync(string configPath, string dataDir, Action<string> log,
        Action<LoadProgressUpdate>? progress, LoadProgressTracker tracker, CancellationToken cancellationToken)
    {
        var dbStorage = ResolveDbStorageDir(dataDir);
        var verifyDb = FindVerifyDb(dbStorage);
        if (verifyDb is null)
        {
            log("数据目录中未找到可校验的加密数据库");
            return false;
        }

        log("正在扫描微信进程内存提取密钥（兼容微信 4.1.12+）…");
        progress?.Invoke(tracker.Warmup("正在扫描内存提取密钥…"));
        // #39：内存模式扫描（Parallel.ForEach 全区域）+ 候选密钥 PBKDF2-SHA512 校验是同步重 CPU 活，
        // 直接跑在 WPF UI 线程会把窗口冻结成「未响应」（进度冻在 8%）。下沉线程池。
        var rawKey = await Task.Run(
            () => WeChatKeyExtractor.ExtractRawKey(verifyDb, log, cancellationToken),
            cancellationToken);
        if (rawKey is null)
        {
            log("未能从内存提取密钥。请确认：微信已登录并保持运行；已以管理员身份运行本程序；若仍失败，可能是微信版本过新（>4.1.11）。");
            return false;
        }

        progress?.Invoke(tracker.Warmup("正在派生各库密钥…"));
        log("正在派生各库密钥（每库 PBKDF2，数据库多时较慢）…");
        await WriteKeysAsync(configPath, dbStorage!, rawKey, log, cancellationToken);

        // 重新初始化（不带 --force，期望 wx-cli 读取已写入的密钥）
        log("密钥已写入，重新初始化…");
        try
        {
            await RunAsync(["init"], InitTimeoutSeconds, log, cancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            log($"带密钥初始化失败：{ex.Message}");
        }

        // 兜底：应用层解密全部数据库到 wx-cli 缓存目录
        log("正在尝试应用层解密数据库到缓存目录…");
        progress?.Invoke(tracker.Warmup("正在应用层解密数据库…"));
        var cacheDir = Path.Combine(
            Path.GetDirectoryName(configPath)!,
            "cache", AccountNameFromDir(dbStorage!), "db_storage");
        try
        {
            var count = await Task.Run(
                () => DecryptAllTo(rawKey, dbStorage!, cacheDir, log, cancellationToken),
                cancellationToken);
            log($"已解密 {count} 个数据库到 {cacheDir}");
        }
        catch (Exception ex)
        {
            log($"应用层解密失败：{ex.Message}");
            return false;
        }

        try
        {
            await RunAsync(["init"], InitTimeoutSeconds, log, cancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            log($"缓存解密后初始化仍失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>将 rawKey 派生的各库加密密钥写入 all_keys.json，并更新 config.json 的 keys_file/your_wxid。</summary>
    /// #39：逐库 PBKDF2-SHA512（25.6 万轮）是同步重 CPU 活，调用方须包 Task.Run 下沉线程池。
    private static async Task WriteKeysAsync(string configPath, string dbStorageDir, byte[] rawKey,
        Action<string> log, CancellationToken cancellationToken)
    {
        var dbFiles = Directory.EnumerateFiles(dbStorageDir, "*.db", SearchOption.AllDirectories).ToList();
        var keys = await Task.Run(() =>
        {
            var map = new Dictionary<string, object>();
            foreach (var dbPath in dbFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var salt = WeChatDbCrypto.ReadSalt(dbPath);
                if (salt is null) continue;
                var encKey = WeChatDbCrypto.DeriveEncKey(rawKey, salt);
                var rel = Path.GetRelativePath(dbStorageDir, dbPath).Replace('\\', '/');
                map[rel] = new { enc_key = Convert.ToHexString(encKey).ToLowerInvariant() };
            }
            return map;
        }, cancellationToken);

        var keysFile = Path.Combine(Path.GetDirectoryName(configPath)!, "all_keys.json");
        await File.WriteAllTextAsync(keysFile,
            JsonSerializer.Serialize(keys, new JsonSerializerOptions { WriteIndented = true }),
            cancellationToken);
        log($"应用层密钥已写入：{keysFile}（{keys.Count} 个库）");

        await UpdateConfigFieldsAsync(configPath, new Dictionary<string, string>
        {
            ["keys_file"] = keysFile,
            ["your_wxid"] = AccountNameFromDir(dbStorageDir),
        }, log);
    }

    /// <summary>应用层解密 db_storage 下全部数据库到目标目录（保持相对结构）。#39：同步重活，调用方包 Task.Run。</summary>
    private static int DecryptAllTo(byte[] rawKey, string dbStorageDir, string destDir, Action<string> log, CancellationToken ct)
    {
        var count = 0;
        var dbFiles = Directory.EnumerateFiles(dbStorageDir, "*.db", SearchOption.AllDirectories).ToList();
        foreach (var dbPath in dbFiles)
        {
            ct.ThrowIfCancellationRequested();
            count++;
            try
            {
                var rel = Path.GetRelativePath(dbStorageDir, dbPath);
                var dest = Path.Combine(destDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                log($"解密数据库 {count}/{dbFiles.Count}：{rel}");
                var plain = WeChatDbCrypto.DecryptDatabase(rawKey, dbPath);
                File.WriteAllBytes(dest, plain);
            }
            catch (Exception ex)
            {
                log($"解密失败：{Path.GetFileName(dbPath)}（{ex.Message}）");
            }
        }
        return count;
    }

    private static string? ResolveDbStorageDir(string dataDir)
    {
        if (Directory.Exists(Path.Combine(dataDir, "db_storage")))
            return Path.Combine(dataDir, "db_storage");
        if (Path.GetFileName(dataDir).Equals("db_storage", StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(dataDir))
            return dataDir;
        foreach (var account in SafeEnumerateDirectories(dataDir))
        {
            var dbStorage = Path.Combine(account, "db_storage");
            if (Directory.Exists(dbStorage)) return dbStorage;
        }
        return Directory.Exists(dataDir) ? dataDir : null;
    }

    /// <summary>选择用于密钥校验的数据库（优先消息库，其次任意最大的 .db）。</summary>
    private static string? FindVerifyDb(string? dbStorageDir)
    {
        if (string.IsNullOrEmpty(dbStorageDir) || !Directory.Exists(dbStorageDir)) return null;
        foreach (var rel in new[]
                 {
                     @"message\message_0.db",
                     @"session\session.db",
                     @"favorite\favorite_fts.db",
                     @"head_image\head_image.db",
                 })
        {
            var p = Path.Combine(dbStorageDir, rel);
            if (File.Exists(p) && new FileInfo(p).Length >= WeChatDbCrypto.PageSize) return p;
        }
        try
        {
            return Directory.EnumerateFiles(dbStorageDir, "*.db", SearchOption.AllDirectories)
                .Where(f => new FileInfo(f).Length >= WeChatDbCrypto.PageSize)
                .OrderByDescending(f => new FileInfo(f).Length)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>从 db_storage 路径提取账号目录名（如 wxid_xxx_xxxx）。</summary>
    private static string AccountNameFromDir(string dbStorageDir)
    {
        var dir = dbStorageDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Path.GetFileName(dir).Equals("db_storage", StringComparison.OrdinalIgnoreCase))
            dir = Path.GetDirectoryName(dir) ?? dir;
        return Path.GetFileName(dir);
    }

    /// <summary>写 db_dir 到 config.json（不存在则创建）。</summary>
    private static async Task WriteDataDirToConfigAsync(string configPath, string dbDir, Action<string> log)
    {
        var dir = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        if (!File.Exists(configPath))
        {
            await File.WriteAllTextAsync(configPath,
                JsonSerializer.Serialize(new { db_dir = dbDir },
                    new JsonSerializerOptions { WriteIndented = true }));
            log($"已创建配置并写入数据目录：{configPath}");
            return;
        }
        await UpdateConfigFieldsAsync(configPath, new Dictionary<string, string> { ["db_dir"] = dbDir }, log);
    }

    /// <summary>合并更新 config.json 中的字符串字段（保留其他字段）。</summary>
    private static async Task UpdateConfigFieldsAsync(string configPath, IReadOnlyDictionary<string, string> updates, Action<string> log)
    {
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(configPath));
        var writer = new MemoryStream();
        using (var jsonWriter = new Utf8JsonWriter(writer, new JsonWriterOptions { Indented = true }))
        {
            jsonWriter.WriteStartObject();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (updates.TryGetValue(prop.Name, out var newValue))
                    jsonWriter.WriteString(prop.Name, newValue);
                else
                    prop.WriteTo(jsonWriter);
            }
            foreach (var (name, value) in updates)
            {
                if (!doc.RootElement.TryGetProperty(name, out _))
                    jsonWriter.WriteString(name, value);
            }
            jsonWriter.WriteEndObject();
        }
        await File.WriteAllBytesAsync(configPath, writer.ToArray());
        log($"已更新配置：{string.Join("、", updates.Keys)}");
    }

    /// <summary>深度受限地枚举目录，权限错误静默跳过。</summary>
    private static IEnumerable<string> ScanForXwechatFiles(string dir, int depth, int maxDepth)
    {
        if (depth > maxDepth) yield break;
        IEnumerable<string> subDirs;
        try { subDirs = Directory.EnumerateDirectories(dir); }
        catch { yield break; }

        foreach (var sub in subDirs)
        {
            var name = Path.GetFileName(sub);
            if (name.Equals("xwechat_files", StringComparison.OrdinalIgnoreCase))
            {
                yield return sub;
                continue;
            }
            if (name is "Windows" or "$Recycle.Bin" or "System Volume Information" or "Recovery" or "Program Files" or "Program Files (x86)")
                continue;
            foreach (var found in ScanForXwechatFiles(sub, depth + 1, maxDepth))
                yield return found;
        }
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string dir)
    {
        try { return Directory.EnumerateDirectories(dir); }
        catch { return []; }
    }

    public async Task<IReadOnlyList<ContactItem>> LoadSessionsAsync(
        Action<string> log,
        Action<LoadProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var tracker = new LoadProgressTracker();
        tracker.Reset();
        progress?.Invoke(tracker.Estimated("正在连接 wx-cli…"));
        log("正在加载会话列表（数据量大时请耐心等待）…");

        using var tickCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ = RunProgressTicker(tickCts.Token, tracker, progress, "正在读取会话数据…");

        try
        {
            try
            {
                return await QuerySessionsAsync(log, tracker, progress, cancellationToken);
            }
            catch (Exception ex) when (IsDecryptFailure(ex.Message))
            {
                // #38：缓存密钥与数据库不匹配时 wx-cli 报「错误: 无法解密 session.db」。
                // 旧代码把错误直接抛给用户，而「准备数据」又走缓存路径（拿同一份失效密钥），
                // 导致启动自动加载 + 手动准备数据都在同一个错误上空转、无法自愈。
                // 这里自动清除失效密钥并重新扫描（含应用层内存扫描兜底），然后重试一次。
                log("检测到数据库解密失败（已保存的密钥与数据库不匹配），正在自动重新扫描密钥…");
                progress?.Invoke(tracker.Warmup("检测到密钥失效，正在重新扫描密钥…"));
                await RecoverStaleKeysAsync(log, progress, tracker, cancellationToken);
                log("密钥已更新，正在重新读取会话列表…");
                progress?.Invoke(tracker.Warmup("正在重新读取会话数据…"));
                return await QuerySessionsAsync(log, tracker, progress, cancellationToken);
            }
        }
        finally
        {
            tickCts.Cancel();
        }
    }

    /// <summary>执行一次 sessions 查询并解析结果（LoadSessionsAsync 的查询主体，便于自愈后重试）。</summary>
    private async Task<IReadOnlyList<ContactItem>> QuerySessionsAsync(
        Action<string> log,
        LoadProgressTracker tracker,
        Action<LoadProgressUpdate>? progress,
        CancellationToken cancellationToken)
    {
        // Windows wx-cli sessions 仅支持 limit，无 offset；使用超大 limit 且带超时兜底
        var output = await RunAsync(
            ["sessions", "--json", "-n", "999999"],
            SessionsTimeoutSeconds,
            log,
            cancellationToken);

        // #39：超大 JSON 的解析放线程池，避免 UI 线程卡顿
        var items = await Task.Run(() => ParseSessions(output), cancellationToken);
        var count = items.Count;
        progress?.Invoke(tracker.Actual(count, count, $"已加载 {count} 个会话"));
        progress?.Invoke(tracker.Complete($"已加载 {count} 个会话"));
        log($"已加载 {count} 个会话");
        return items;
    }

    /// <summary>
    /// 「无法解密」自愈：清除失效密钥（all_keys.json + config 里的 keys_file/your_wxid），
    /// 再走完整初始化（init --force → 数据目录检测 → 应用层内存密钥提取兜底）（#38）。
    /// </summary>
    private async Task RecoverStaleKeysAsync(
        Action<string> log,
        Action<LoadProgressUpdate>? progress,
        LoadProgressTracker tracker,
        CancellationToken cancellationToken)
    {
        var configPath = GetConfigPath();
        var savedDbDir = await ReadSavedDbDirAsync(configPath);
        try { await ClearSavedKeysAsync(configPath, log); }
        catch (Exception ex) { log($"清除失效密钥失败：{ex.Message}"); }
        await InitFreshAsync(configPath, savedDbDir, log, progress, tracker, cancellationToken);
    }

    /// <summary>读取 config.json 中的 db_dir（用户自定义微信数据目录），失败返回 null。</summary>
    private static async Task<string?> ReadSavedDbDirAsync(string configPath)
    {
        try
        {
            if (!File.Exists(configPath)) return null;
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(configPath));
            if (doc.RootElement.TryGetProperty("db_dir", out var el)
                && el.ValueKind == JsonValueKind.String)
            {
                var value = el.GetString();
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
        }
        catch
        {
            // 读取失败按「无自定义目录」处理，交由自动检测兜底
        }
        return null;
    }

    /// <summary>
    /// 校验「已保存的密钥 + 解密缓存」是否真的可用：跑一次最小查询（sessions --json -n 1）。
    /// 返回 false 仅表示 wx-cli 明确报了「无法解密 &lt;db&gt;」（密钥与数据库不匹配，需重扫密钥）；
    /// 探测本身的其他失败（超时 / daemon 异常等）不判定缓存失效，返回 true 交由既有流程处理（#38）。
    /// </summary>
    private async Task<bool> VerifyCacheReadableAsync(Action<string> log, CancellationToken cancellationToken)
    {
        try
        {
            var output = await RunAsync(
                ["sessions", "--json", "-n", "1"],
                ProbeTimeoutSeconds,
                log,
                cancellationToken);
            if (IsDecryptFailure(output))
            {
                log("缓存密钥校验失败：wx-cli 报告无法解密数据库");
                return false;
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsDecryptFailure(ex.Message))
        {
            log($"缓存密钥校验失败：{TrimFailureOutput(ex.Message)}");
            return false;
        }
        catch (Exception ex)
        {
            log($"缓存密钥校验未完成（{ex.Message}），继续按原流程加载…");
            return true;
        }
    }

    public async Task<int> ExportAsync(
        ContactItem contact,
        string outputDir,
        bool includeMedia = false,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        log ??= _ => { };
        Directory.CreateDirectory(outputDir);
        // 始终使用唯一的 wxid/username 作为查询条件，避免 DisplayName 不唯一导致导出错位
        var query = contact.Id;
        log($"导出：{contact.DisplayName}（{contact.Id}）{(includeMedia ? "（含媒体）" : "")}");

        var txtPath = Path.Combine(outputDir, "chat.txt");
        var jsonPath = Path.Combine(outputDir, "chat.json");
        var csvPath = Path.Combine(outputDir, "chat.csv");

        await RunAsync([
            "export", query,
            "--format", "txt",
            "-o", txtPath,
            "--limit", "999999"
        ], ExportTimeoutSeconds, log, cancellationToken);

        await RunAsync([
            "export", query,
            "--format", "json",
            "-o", jsonPath,
            "--limit", "999999"
        ], ExportTimeoutSeconds, log, cancellationToken);

        if (includeMedia)
        {
            var mdPath = Path.Combine(outputDir, "chat.md");
            try
            {
                await RunAsync([
                    "export", query,
                    "--format", "markdown",
                    "-o", mdPath,
                    "--limit", "999999"
                ], ExportTimeoutSeconds, log, cancellationToken);
            }
            catch (Exception ex)
            {
                log($"媒体导出提示：Markdown/附件导出未完成（{ex.Message}）");
            }

            await EmojiExporter.ExportEmojisAsync(outputDir, log, cancellationToken);
            await ImageExporter.ExportImagesAsync(outputDir, log, cancellationToken);
        }

        var count = await WriteCsvFromJsonAsync(jsonPath, csvPath);
        if (count == 0)
            count = CountMessagesInJsonFile(jsonPath);
        if (count == 0 && File.Exists(txtPath))
            count = CountTxtMessages(txtPath);

        if (count > 0)
            log($"共导出 {count} 条消息");
        else
            log("警告：导出目录中未找到消息记录，请查看上方 wx-cli 日志");

        return count;
    }

    private static async Task RunProgressTicker(
        CancellationToken cancellationToken,
        LoadProgressTracker tracker,
        Action<LoadProgressUpdate>? progress,
        string message)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                progress?.Invoke(tracker.Estimated(message));
                await Task.Delay(500, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // expected
        }
    }

    private static string GetConfigPath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".wx-cli", "config.json");
    }

    /// <summary>
    /// 等待进程退出：只等进程句柄（HasExited），**不**等待重定向输出管道 EOF。
    /// #50：Process.WaitForExitAsync 在进程退出后还会等 stdout/stderr 管道 EOF；wx.exe 的
    /// sessions/export 会拉起常驻 wx-daemon 子进程并继承管道写端，EOF 永远不来 → 挂到超时。
    /// 返回 false 表示超时（进程树已被 kill）；用户取消时 kill 后抛 OperationCanceledException。
    /// </summary>
    public static async Task<bool> WaitForExitNoEofAsync(
        Process process, int? timeoutSeconds, CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        while (!process.HasExited)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (timeoutSeconds is int secs && sw.ElapsedMilliseconds >= secs * 1000L)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* ignore */ }
                return false;
            }
            await Task.Delay(50, CancellationToken.None);
        }
        return true;
    }

    private async Task<string> RunAsync(
        IReadOnlyList<string> args,
        int? timeoutSeconds,
        Action<string> log,
        CancellationToken cancellationToken)
        => await RunAsyncCore(args, timeoutSeconds, log, cancellationToken, allowDaemonRecovery: true);

    private async Task<string> RunAsyncCore(
        IReadOnlyList<string> args,
        int? timeoutSeconds,
        Action<string> log,
        CancellationToken cancellationToken,
        bool allowDaemonRecovery)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ExecutablePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var gate = new object();
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var sw = Stopwatch.StartNew();
        long lastOutputMs = 0;
        var finished = false;

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (gate)
            {
                if (finished) return;
                stdout.AppendLine(e.Data);
            }
            Volatile.Write(ref lastOutputMs, sw.ElapsedMilliseconds);
            log(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (gate)
            {
                if (finished) return;
                stderr.AppendLine(e.Data);
            }
            Volatile.Write(ref lastOutputMs, sw.ElapsedMilliseconds);
            if (!string.IsNullOrWhiteSpace(e.Data))
                log(e.Data);
        };

        if (!process.Start())
            throw new InvalidOperationException("无法启动 wx-cli");

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // #50：不能用 WaitForExitAsync —— 它在进程退出后还要等 stdout/stderr 管道 EOF。
        // wx-cli-again（v0.8.1 起）的 sessions/export 等命令会自动拉起常驻 wx-daemon 子进程，
        // daemon 会继承 wx.exe 的标准输出管道写端（即使它自己的 stdout 被重定向到日志文件），
        // 于是 wx.exe 早已退出、输出也打印完了，管道 EOF 却永远不来 → WaitForExitAsync 挂到超时。
        // 改为轮询 HasExited 只等进程句柄（不碰管道 EOF），退出后再等输出安静一小段即收工。
        string SnapshotOutput()
        {
            lock (gate) return stdout + "\n" + stderr;
        }

        var exited = await WaitForExitNoEofAsync(process, timeoutSeconds, cancellationToken);
        if (!exited)
        {
            // daemon 拉起失败时 wx.exe 可能不退出（挂起），超时 kill 后同样清理残留并重试一次
            if (allowDaemonRecovery && IsDaemonStartupFailure(SnapshotOutput()))
            {
                log("检测到 wx-daemon 启动异常（命令挂起），正在清理残留 daemon 并重试…");
                await RecoverDaemonAsync(log, cancellationToken);
                return await RunAsyncCore(args, timeoutSeconds, log, cancellationToken, allowDaemonRecovery: false);
            }
            throw new InvalidOperationException(
                timeoutSeconds is int s
                    ? $"wx-cli 执行超时（>{s} 秒）。若尚未准备数据，请先点击「准备数据」；数据库较大时请耐心等待后重试。"
                    : "wx-cli 执行已取消。");
        }

        // 进程已退出：把管道里剩余的已缓冲输出读完再返回（连续 200ms 无新行即认为读完，最多再等 3 秒；
        // daemon 占着管道写端，EOF 不会到来，不能等 EOF）。
        var exitAtMs = sw.ElapsedMilliseconds;
        while (sw.ElapsedMilliseconds - Math.Max(exitAtMs, Volatile.Read(ref lastOutputMs)) < 200
               && sw.ElapsedMilliseconds - exitAtMs < 3000)
        {
            await Task.Delay(25, CancellationToken.None);
        }

        string combined;
        lock (gate)
        {
            finished = true;
            combined = stdout + "\n" + stderr;
        }
        if (process.ExitCode != 0)
        {
            // wx.exe 内部拉起 wx-daemon 失败（启动超时/无法启动）：清理残留后重试一次
            if (allowDaemonRecovery && IsDaemonStartupFailure(combined))
            {
                log("检测到 wx-daemon 启动异常，正在清理残留 daemon 并重试…");
                await RecoverDaemonAsync(log, cancellationToken);
                return await RunAsyncCore(args, timeoutSeconds, log, cancellationToken, allowDaemonRecovery: false);
            }
            throw new InvalidOperationException(TrimFailureOutput(combined) + BuildDaemonLogHint(combined));
        }

        return combined.ToString();
    }

    /// <summary>判断 wx-cli 输出是否为「wx-daemon 启动失败」（闭源 wx.exe 内部错误，非应用层文案）。</summary>
    private static bool IsDaemonStartupFailure(string output) =>
        output.Contains(DaemonStartTimeoutMarker, StringComparison.Ordinal)
        || output.Contains(DaemonStartFailedMarker, StringComparison.Ordinal);

    /// <summary>
    /// 清理残留 wx-daemon：先 wx.exe daemon stop（干净停止），再删除 %APPDATA%\Tencent\xwechat\config\ 下
    /// 的 daemon.pid / daemon.sock 残留（pid 残留会让新 daemon 误判"已运行"而连不上管道），最后等待管道释放。
    /// </summary>
    private async Task RecoverDaemonAsync(Action<string> log, CancellationToken cancellationToken)
    {
        try
        {
            log("正在停止残留 wx-daemon…");
            await RunAsyncCore(["daemon", "stop"], 20, log, cancellationToken, allowDaemonRecovery: false);
        }
        catch (Exception ex)
        {
            log($"停止残留 wx-daemon 失败（忽略）：{ex.Message}");
        }

        var cfgDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Tencent", "xwechat", "config");
        foreach (var name in new[] { "daemon.pid", "daemon.sock" })
        {
            try
            {
                var p = Path.Combine(cfgDir, name);
                if (File.Exists(p))
                {
                    File.Delete(p);
                    log($"已清理残留文件：{p}");
                }
            }
            catch (Exception ex)
            {
                log($"清理残留文件失败：{name}（{ex.Message}）");
            }
        }

        await Task.Delay(1500, cancellationToken);
    }

    /// <summary>daemon 启动失败时附加 %APPDATA%\Tencent\xwechat\config\daemon.log 尾部，便于用户直接定位根因。</summary>
    private static string BuildDaemonLogHint(string failureOutput)
    {
        if (!IsDaemonStartupFailure(failureOutput))
            return "";
        var logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Tencent", "xwechat", "config", "daemon.log");
        try
        {
            if (!File.Exists(logPath))
                return $"\n\n提示：wx-daemon 日志不存在（{logPath}）。常见原因：残留 daemon.pid 或杀毒软件拦截 wx-daemon 子进程。";
            var lines = File.ReadAllLines(logPath)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .TakeLast(12);
            var tail = string.Join("\n", lines);
            return $"\n\n—— wx-daemon 日志尾部（{logPath}）——\n{tail}";
        }
        catch (Exception ex)
        {
            return $"\n\n提示：读取 wx-daemon 日志失败（{ex.Message}）。日志位置：{logPath}";
        }
    }

    private static string TrimFailureOutput(string text)
    {
        var lines = text
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith("note:", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (lines.Count == 0)
            return "wx-cli 执行失败";

        // 显示最后 3 行错误信息，便于定位问题
        var tail = lines.Count > 3 ? lines[^3..] : lines;
        return string.Join(" | ", tail);
    }

    private static List<ContactItem> ParseSessions(string output)
    {
        var json = ExtractJson(output);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        IEnumerable<JsonElement> rows = root.ValueKind switch
        {
            JsonValueKind.Array => root.EnumerateArray(),
            JsonValueKind.Object when root.TryGetProperty("results", out var results) => results.EnumerateArray(),
            JsonValueKind.Object when root.TryGetProperty("items", out var items) => items.EnumerateArray(),
            JsonValueKind.Object when root.TryGetProperty("sessions", out var sessions) => sessions.EnumerateArray(),
            JsonValueKind.Object => [root],
            _ => []
        };

        var list = new List<ContactItem>();
        foreach (var row in rows)
        {
            var username = GetString(row, "username", "id", "wxid") ?? "";
            if (string.IsNullOrWhiteSpace(username) || username == "@placeholder_foldgroup")
                continue;

            // wx-cli-again（vendor 2026-12 起）sessions 行的会话名在 "chat" 字段；旧版为 display/name/title
            var display = GetString(row, "chat", "display", "display_name", "name", "title") ?? username;
            display = CleanDisplayName(display, username);
            var summary = (GetString(row, "summary", "last_message", "preview") ?? "")
                .Replace('\n', ' ');
            var ts = GetLong(row, "sort_timestamp", "last_timestamp", "timestamp", "time") ?? 0;
            var chatType = GetString(row, "chat_type", "type") ?? "";

            list.Add(new ContactItem
            {
                Id = username,
                DisplayName = display,
                NickName = display,
                Remark = "",
                Kind = ResolveKind(username, chatType),
                LastTime = FormatTime(ts),
                LastTimestamp = ts,
                Summary = summary
            });
        }

        return list.OrderByDescending(c => c.LastTimestamp).ToList();
    }

    private static ContactKind ResolveKind(string username, string chatType)
    {
        if (username.EndsWith("@chatroom", StringComparison.OrdinalIgnoreCase)
            || chatType.Equals("group", StringComparison.OrdinalIgnoreCase))
            return ContactKind.Group;

        if (username.StartsWith("gh_", StringComparison.OrdinalIgnoreCase)
            || chatType.Equals("official_account", StringComparison.OrdinalIgnoreCase))
            return ContactKind.Official;

        return ContactKind.Friend;
    }

    private static string CleanDisplayName(string raw, string username)
    {
        var suffixes = new[] { $"（{username}）", $"({username})" };
        foreach (var suffix in suffixes)
        {
            var idx = raw.IndexOf(suffix, StringComparison.Ordinal);
            if (idx >= 0)
                return raw[..idx].Trim();
        }
        return raw.Trim();
    }

    private static string FormatTime(long ts)
    {
        if (ts <= 0) return "";
        var seconds = ts > 9999999999 ? ts / 1000 : ts;
        var dt = DateTimeOffset.FromUnixTimeSeconds(seconds).ToOffset(TimeSpan.FromHours(8));
        return dt.ToString("yyyy-MM-dd HH:mm:ss");
    }

    private static string ExtractJson(string output)
    {
        var startObj = output.IndexOf('{');
        var startArr = output.IndexOf('[');
        int start;
        char endChar;
        if (startObj >= 0 && (startArr < 0 || startObj < startArr))
        {
            start = startObj;
            endChar = '}';
        }
        else if (startArr >= 0)
        {
            start = startArr;
            endChar = ']';
        }
        else
        {
            throw new InvalidOperationException("wx-cli 返回的数据格式无效");
        }

        var end = output.LastIndexOf(endChar);
        if (end < start)
            throw new InvalidOperationException("wx-cli 返回的数据格式无效");

        return output[start..(end + 1)];
    }

    private static string? GetString(JsonElement el, params string[] names)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in names)
        {
            if (el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
                return prop.GetString();
        }
        return null;
    }

    private static long? GetLong(JsonElement el, params string[] names)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in names)
        {
            if (!el.TryGetProperty(name, out var prop)) continue;
            // ⚠️ JsonElement.TryGetInt64 在非 Number 的 ValueKind 上会抛 InvalidOperationException（不是 false）
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var n))
                return n;
            if (prop.ValueKind == JsonValueKind.String && long.TryParse(prop.GetString(), out var parsed))
                return parsed;
        }
        return null;
    }

    private static async Task<int> WriteCsvFromJsonAsync(string jsonPath, string csvPath)
    {
        if (!File.Exists(jsonPath))
            return 0;

        var json = await File.ReadAllTextAsync(jsonPath);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        IEnumerable<JsonElement> messages = root.ValueKind switch
        {
            JsonValueKind.Array => root.EnumerateArray(),
            JsonValueKind.Object when root.TryGetProperty("items", out var items) => items.EnumerateArray(),
            JsonValueKind.Object when root.TryGetProperty("results", out var results) => results.EnumerateArray(),
            JsonValueKind.Object when root.TryGetProperty("messages", out var messagesProp) => messagesProp.EnumerateArray(),
            _ => []
        };

        var rows = messages.ToList();
        if (rows.Count == 0)
            return 0;

        var sb = new StringBuilder();
        sb.Append('\uFEFF');
        sb.AppendLine("时间,发送者,类型,内容");

        foreach (var msg in rows)
        {
            var time = GetString(msg, "time", "timestamp_str") ?? FormatTime(GetLong(msg, "timestamp", "create_time") ?? 0);
            var sender = GetString(msg, "sender", "sender_display", "from") ?? "";
            var type = GetString(msg, "type", "msg_type", "type_name") ?? "";
            var content = GetString(msg, "content", "text", "message") ?? "";
            content = content.Replace("\"", "\"\"");
            sb.AppendLine($"\"{time}\",\"{sender}\",\"{type}\",\"{content}\"");
        }

        await File.WriteAllTextAsync(csvPath, sb.ToString(), Encoding.UTF8);
        return rows.Count;
    }

    private static int CountMessagesInJsonFile(string jsonPath)
    {
        if (!File.Exists(jsonPath))
            return 0;

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
                return root.GetArrayLength();

            if (root.TryGetProperty("conversation", out var conversation)
                && conversation.ValueKind == JsonValueKind.Object
                && conversation.TryGetProperty("message_count", out var mc)
                && mc.ValueKind == JsonValueKind.Number
                && mc.TryGetInt32(out var messageCount))
                return messageCount;

            foreach (var key in new[] { "items", "messages", "results" })
            {
                if (root.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                    return arr.GetArrayLength();
            }

            if (root.TryGetProperty("paging", out var paging)
                && paging.ValueKind == JsonValueKind.Object
                && paging.TryGetProperty("returned", out var returned)
                && returned.ValueKind == JsonValueKind.Number
                && returned.TryGetInt32(out var n))
                return n;
        }
        catch
        {
            // ignore parse errors
        }

        return 0;
    }

    private static int CountTxtMessages(string txtPath)
    {
        var lines = File.ReadLines(txtPath).ToList();
        var bracketCount = lines.Count(line => line.StartsWith('['));
        if (bracketCount > 0)
            return bracketCount;

        var header = lines.FirstOrDefault(l => l.Contains('条') && l.Contains("消息"));
        if (header is not null)
        {
            var digits = new string(header.Where(char.IsDigit).ToArray());
            if (int.TryParse(digits, out var count) && count > 0)
                return count;
        }

        return 0;
    }
}
