# Changelog

All notable changes to this project are documented in this file.

## [2.21.11] - 2027-01-02

### Fixed（issue #49 跟进 / #34: Windows 导出报「requires an element of type 'Number', but the target element has type 'String'」）

- **修复: Windows 单文件 HTML 导出解析 `type` 字段时抛 Number/String 类型错误（#49 导出页报错、#34 同症状老问题）**
  - 根因: wx-cli-again（v2.21.9 起 Windows 内置 wx.exe）的 `export --format json` 里每条消息的 `type` 是**本地化字符串**（"文本"/"图片"/"链接/文件"…），而不是数字 `msg_type`。`SingleFileExporter.GetInt` 原先写的是 `el.TryGetProperty(key, out var v) && v.TryGetInt32(out var n)` —— 误以为 `JsonElement.TryGetInt32` 对非 Number 会返回 false，**实际会抛 InvalidOperationException**（System.Text.Json 的行为：ValueKind 不是 Number 就抛「requires an element of type 'Number', but the target element has type 'String'」）。于是导出完 txt/json 后进入生成单文件 HTML 时，第一条消息就抛错弹窗
  - Fix: `GetInt` 先判 `ValueKind == Number` 再 `TryGetInt32`（字符串数字兼容 `int.TryParse`）；同时兼容 wx-cli-again 的 `type_code`/`type_id` 数字字段
- **同类加固（同一根因模式，导出 JSON 解析）**
  - `SingleFileExporter.ParseRow`：`row`/`message`/`media_files` 先判 ValueKind（非对象调 TryGetProperty 会抛「requires an element of type 'Object'」；media_files 里非字符串元素调 GetString 会抛）
  - `WxCliService.GetString/GetLong`、`CountMessagesInJsonFile`（`message_count`/`returned` 的 `TryGetInt32` 加 ValueKind 守卫）
  - `ChatStatsReport.GetMedia`、`EmojiExporter`/`ImageExporter` 追加 media_files 时过滤非字符串元素
- **修复: 聊天统计报告必抛 `ObjectDisposedException: JsonDocument`**（同轮行为台发现）
  - 根因: `ChatStatsReport.WriteReport` 在 `using var doc` 块内把 `JsonElement` 列表存到 `rows`，离开 using 后 doc 已 Dispose，后续访问 `row.ValueKind` 抛异常。改为取行时 `Clone()`（脱离 doc 生命周期）
  - 同一模式同时在 `IncrementalExport.FilterArtifacts` 修复（`rows` 越出 using 使用）
- **修复: 全文搜索索引构建必抛 `ParameterName must be set.`**（同轮行为台发现）
  - 根因: `SearchIndexService.Build` 的 `insert.CreateParameter()` 未设置 `ParameterName`（Microsoft.Data.Sqlite 不会自动命名），而 SQL 用 `$c/$t/$s/$x` 命名参数 → 任何开启「生成全文搜索索引」（默认开）的导出都会在最后一步抛错
  - Fix: 四个参数显式设置 `ParameterName = "$c"/"$t"/"$s"/"$x"`
- 验证: 行为台（net8.0 console 链接真实 SingleFileExporter/ChatStatsReport/EBookExporter/ExportIndexBuilder/SearchIndexService/AnnualReportService/CalendarExtractService/IncrementalExport/Watermark + Microsoft.Data.Sqlite 8.0.11）：wx-cli-again 真实形状的 chat.json（`"type":"文本"` 等）修复前 3/4 用例复现完全一致的报错，修复后 4/4 用例 + 全后处理管线（HTML/统计/EPUB/文档版/索引页/搜索索引/年报/日历/水印/增量）ALL PASS；Windows 主工程编译 0 错 0 警

---

## [2.21.10] - 2027-01-02

### Fixed（issue #49 跟进: v2.21.9 后 Windows 准备数据/读取会话卡到 300 秒超时）

- **修复: 等待 wx.exe 不再等 stdout 管道 EOF，解决 wx-cli-again 拉起常驻 wx-daemon 后「输出已打印完却挂到超时」**
  - #49 复访（Windows 10 + 微信 4.2.1.11 + v2.21.9）: 取钥已成功、日志里能看到完整的会话 JSON，但进度停在 30%，约 300 秒后弹「wx-cli 执行超时（>300 秒）」
  - Root cause: wx-cli-again（v0.8.1 起）的 `sessions`/`export` 等命令会自动拉起常驻 `wx-daemon` 子进程；daemon 继承了 wx.exe 的 stdout/stderr 管道写端（即使它自己的输出被重定向到日志文件），所以 wx.exe 早已退出、JSON 也已打印完，但管道 EOF 永远不到来。`WxCliService.RunAsyncCore` 用的 `Process.WaitForExitAsync` 在进程退出后还会等输出管道 EOF（.NET 行为），于是每次都挂到 300 秒超时并被 kill 进程树（连 daemon 一起杀掉，下次又重演）
  - Fix: 新增 `WxCliService.WaitForExitNoEofAsync` —— 轮询 `HasExited` 只等进程句柄（超时/用户取消才 kill 进程树）；进程退出后再等输出安静 200ms（上限 3 秒）收尾，用锁保护 stdout/stderr 缓冲的快照。`DatImageDecoder` 的 `decode-image`（同走 daemon）也换用同一等待方式
  - 验证: 行为台（net8.0 console 链接真实 `WxCliService.cs` + 伪 wx.exe 在 `sessions` 打印完整 JSON 后留一个持写端 30 秒的后台进程）8/8 PASS —— 机制证明（旧 `WaitForExitAsync` 在子进程退出后仍挂 >3 秒复现根因；`WaitForExitNoEofAsync` 126ms 返回）、端到端 `LoadSessionsAsync` 404ms 内完成并解析出 1 个会话（旧代码会挂到 300 秒超时）；既有 6 场景 27 断言自愈行为台全 PASS；Windows/macOS/Linux 三端编译 0 错

---

## [2.21.9] - 2027-01-01

### Fixed（issue #49 / #46: Windows 微信 4.2.x 取钥失败 → 内置 wx.exe 升级为 wx-cli-again v0.8.1）

- **修复: Windows 内置 wx.exe 换为 jackwener/wx-cli-again v0.8.1（Apache-2.0 开源 Rust），支持微信 4.2.x 密钥提取**
  - 背景: v2.21.8 的「4.2.x 暂不支持」拦截只是权宜；上游 wx-cli-again 已在 #13/#14 用「`WCDB.Config.Cipher` 中 99 字节 `x'<64hex_key><32hex_salt>'` 的 32 字节循环 XOR 混淆解码 + 4.x 多进程扫描」修好 4.2.x（报告人在 Windows 微信 4.2.1.11 实测 0/20 → 20/20 库命中，v0.6.4 起发布）。旧 vendor wx.exe 是 2025-08 的闭源构建，没有这一逻辑，所以此前模式 C/D 无论怎么扫都 0 命中
  - 变更: `vendor/windows/wx.exe` 替换为 wx-cli-again v0.8.1 官方 release 资产 `wx-windows-x86_64.exe`（16,894,464 字节，sha256 `0d787163…9562c4`）；移除 v2.21.8 加入的 4.2.x 版本拦截（`WeChatVersionGate`）
  - CLI 契约适配: wx-cli-again 的 `sessions --json` 行把会话名放在 `chat` 字段（旧版是 display/name/title）→ `ParseSessions` 增加 `chat` 候选；`init` 输出从「成功提取 N 个数据库密钥」变为「成功保存 N 个数据库密钥（本次新匹配 N）」，0 密钥时改为非 0 退出并提示「没有任何候选 key 能解密…」→ 零密钥判定正则兼容两种文案
  - 验证: 行为台（伪 wx.exe 按 v0.8.1 真实输出格式，6 场景 / 27 断言）全 PASS——含 `chat`→DisplayName、失效缓存自愈、零密钥非 0 退出抛明确异常、旧式「成功保存 0 个」假成功拦截、越权后重试可用；Windows/macOS/Linux 三端编译 0 错；CI 增加 `wx.exe --version` 冒烟
  - 实机验证: 未在 4.2.x 真机上复测（ECS 微信 4.2.1.11 已就绪，但登录扫码未完成）；4.2.1.11 取钥 20/20 的依据是上游 wx-cli-again 的实测（#14）与本地行为台适配验证。装后如有异常请反馈日志

---

## [2.21.8] - 2027-01-01

### Fixed（issue #49: Windows 微信 4.2.x 点「准备数据」卡在 30% 干等 300 秒）

- **修复: 启动/准备数据前先探测微信版本，4.2.x 立即给出明确结论而不是超时**
  - #49: Windows 10 + 微信 4.2.1.11 + v2.21.7，点「准备数据」后进度卡在 30%，日志先报「错误：无法解密 session.db」再报「wx-cli 执行超时（>300 秒）」并弹超时错误框
  - Root cause: 微信 4.2.x 起解密所需材料不再可从进程内存读取（#46，4.2.1.9 实机模式 C/D 均 0 命中），Windows 端现有两条密钥提取路径（wx-cli init + 应用层内存扫描）都拿不到可用密钥；30% 是 `LoadProgressTracker` 在「数据准备完成」前的封顶值（#42 同款签名），实际是在等 `sessions` 的 300 秒超时
  - Fix: 新增 `WeChatVersionGate`（`Services/WeChatVersionGate.cs`）——从运行中的微信进程（Weixin/WeChat，多开取工作集最大）读文件版本，`>= 4.2` 判定暂不支持；`PrepareDataAsync` 与 `LoadSessionsAsync`（启动自动加载 / 刷新共用）入口先拦截，直接给出可操作提示「当前 Windows 版暂不支持微信 4.2.x 的本地数据库解密（#46），建议降级到 4.1.x 或改用 macOS 版」，不再空等 300 秒；探测失败（微信未运行 / 读不到版本资源）fail-open 按原流程继续，不影响 4.1.x 及更早版本
  - 验证: 行为台（net8.0 console 链接真实 `WeChatVersionGate.cs`）断言版本矩阵 4.2.0.13/4.2.0.53/4.2.1.11/5.0 → 拦截、3.9.12.51/4.0.x/4.1.7/4.1.11.55/4.1.15.13 → 放行、null/乱码 → fail-open；消息不含「密钥」「数据目录」「db_dir」等触发词；Windows/macOS/Linux 三端编译 0 错

---

## [2.21.7] - 2026-11-20

### Fixed（issue #47: Windows「unexpected argument '--data-dir'」）

- **修复: WxCliService 移除 wx.exe（闭源 clap）不支持的 `--data-dir` 参数**
  - #47: Windows 用户微信 4.2.0.53，点「准备数据」时报错 `error: unexpected argument '--data-dir' found | Usage: wx.exe init --force`
  - Root cause: `WxCliService.InitFreshAsync` 在兜底路径中向 wx.exe 发出 `init --force --data-dir <dir>`，但闭源 vendor wx.exe（基于 clap 构建）的参数表中**只有 `--filter/--force/--help/--overwrite/--since/--user`**，不接受 `--data-dir`，导致 clap 立即报错退出；此时 config.json 已由上方 `WriteDataDirToConfigAsync` 写入正确的 `db_dir`，故不需要该参数。
  - Fix: 删除 `--data-dir` 参数，改为依赖已写入 config.json 的 `db_dir`——与 wx.exe 真实配置协议一致（二进制内可见 `读取 config.db_dir 失败` / `请手动编辑 config.json 中的 db_dir 字段`）。
  - 验证: macOS 上搭建行为台（fake wx.exe 模拟 clap 拒收 `--data-dir`），三个场景全部 PASS：① fixed+config-ok → 全程无 `--data-dir`、`PrepareDataAsync` 正常完成；② fixed+config-deny → 无 clap 噪音，走应用层内存扫描兜底链路；③ orig+config-deny → 完整复现原 bug「unexpected argument '--data-dir'」。双端编译 0 错。

---

## [2.21.6] - 2026-11-07

### Fixed（云备份登录/注册间歇性「安全连接失败 / TLS 错误」）

- **修复: 双端云备份鉴权与全部 HTTP 请求增加传输层指数退避重试（macOS + Windows）**
  - 现象: 云备份登录/注册/发验证码间歇报「安全连接失败 / 无法建立安全连接」（Windows）或 TLS 握手错误（macOS），服务端与 CF 隧道实际健康
  - Root cause: 链路固有特性——GFW 中间盒对未备案域名（linminhao.top 经 CF 隧道过国内）间歇性 TLS 重置，单次握手被 RST 即失败；且旧代码鉴权链路（sendCode/login/register）与 Windows 全部请求**无传输层重试**，撞一次失败窗口直接弹错（分块上传/下载虽有重试，但鉴权没有）
  - Fix: 双端对称新增传输层重试——macOS `CloudBackupAPI.withTransportRetry`（1/2/4/8/16s 共 5 次，仅瞬时 URLError/连接失败/5xx/429 重试，4xx 语义错误与用户取消立即上抛，重试耗尽给可操作提示 `networkExhausted`）；Windows `CloudBackupClient.SendWithRetryAsync`（1/2/4/8s 共 5 次，429 尊重 retryAfterSec，POST/DELETE 每次 attempt 重建请求避免复用已发送 Content，超时取消与用户取消区分处理）
  - 行为: 用户点一次登录/注册即可自动跨过间歇失败窗口；持续不可达时给出「网络连接不稳定（多次重试仍失败）」友好文案而非底层 TLS 技术细节

## [2.21.5] - 2026-11-06

### Fixed（issue #45: 导出含日历内容时 macOS 崩溃 SIGTRAP）

- **修复: ICS 行折叠越界崩溃（三端）**
  - #45: macOS 导出含日历/ICS 内容的消息时 `CalendarExtractService.foldIcsLine` 数组越界（Array index out of range → SIGTRAP 闪退）
  - Root cause: 折叠循环 `end = offset + budget` 超出字节尾时，回退循环 `while end < count` 不执行 → `bytes[offset..<end]` 越界；任何 SUMMARY/DESCRIPTION 行超 75 字节（中文约 25 字）必触发
  - Fix: `end` 钳到 `min(offset+budget, count)` 再回退 UTF-8 字符边界；macOS（Swift）与 Windows（C# 同款）同修；Linux（Rust）补齐缺失的行折叠（此前超长行违反 RFC 5545 75-octet 规则）
  - 行为验证: 修复前基线在真实数据上复现 SIGTRAP；修复后 mac 端到端 PASS（maxLineOctets=75）、Win 端到端 PASS、Linux cargo 回归测试 21/21 通过
## [2.21.4] - 2026-10-30

### Fixed（issue #44: 导出后缺少 .html 文件）

- **修复: Single-file HTML export kembali ke workflow** (v2.12.0 menghapusnya)
  - #44: User melaporkan bahwa setelah export, tidak ada file `[kontak].html`, `transcript.txt`, atau `.ocr`
  - Root cause: Di v2.12.0, `SingleFileExporter.writeHTML()` dihapus dari workflow utama saat migrasi ke 3 mode export (categorized/textOnly/all)
  - Fix: Tambahkan kembali `SingleFileExporter.writeHTML()` untuk setiap kontak setelah mode export (default: enabled)
  - Opsi `singleFileHtmlEnabled` default = true (retrofit: existing users tanpa setting baru = false, jadi perlu enable manual)
  - Toggle UI baru di SettingsView: "单文件 HTML 导出" (doc.fill icon)
  - `transcript.txt`: TIDAK ADA BUG - user tidak punya whisper.cpp, jadi skip normal
  - `.ocr.txt`: DIBUAT dengan benar, masuk ke folder "其他" di categorized mode - user mungkin tidak cari di situ

### Changed

- Default behavior: single-file HTML export ON by default untuk user baru (existing users perlu toggle on manual)
- SettingsView: Tambah section "单文件 HTML 导出" dengan toggle dan description

### Added

- `ExportModePreferences.singleFileHtmlEnabled` (UserDefaults key: `export.singleFileHtml`, default: true)
- `AppViewModel.singleFileHtmlEnabled` + `setSingleFileHtmlEnabled()`
- Settings UI toggle untuk single-file HTML export

### Files changed

- `Sources/WeChatExporter/Models/ExportMode.swift` (+2 properties)
- `Sources/WeChatExporter/ViewModels/AppViewModel.swift` (+3 lines)
- `Sources/WeChatExporter/Views/SettingsView.swift` (+1 line)

### Build

- `build_app.sh`: 2.21.3 → 2.21.4, Build 37 → 38
- `Windows/WeChatExporter.Windows.csproj`: 2.21.3 → 2.21.4

---
