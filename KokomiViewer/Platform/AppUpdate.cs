using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Android.Content.PM;
using Android.OS;

namespace TiefseeFilterApp
{
    /// <summary>
    /// 「关于」和检查更新（做法同电脑版 UpdateCheck.cs）：每天查一次安卓版仓库 GitHub Releases 的最新版本，连不上时查 Gitee 镜像；
    /// 有新版时网页左上角图标显示小红点。「下载并安装」：下载 APK → 核对大小和 SHA-256 → 核对包名、版本、签名和这个 App 一样 → 交给系统安装。
    /// 设置和上次的结果存在 files/app_update.json，下载的安装包放在 cache/update（装好新版后删掉）。
    /// </summary>
    internal static partial class Program
    {
        private const string AppUpdRepo = "kokomichanchan/Kokomi-AI-Image-Finder-Android";
        private const string AppUpdGitee = "kokomichan/Kokomi-AI-Image-Finder-Android";
        internal const string AppGithubPage = "https://github.com/" + AppUpdRepo;
        internal const string AppGiteePage = "https://gitee.com/" + AppUpdGitee;
        private const string PcGithubPage = "https://github.com/kokomichanchan/Kokomi-AI-Image-Finder/releases/latest";   // 电脑版下载页（「关于」→ 电脑版）
        private const string PcGiteePage = "https://gitee.com/kokomichan/Kokomi-AI-Image-Finder/releases";
        private static readonly Regex AppApkRe = new Regex(@"^Kokomi-AI-Image-Finder-Android-v\d+(\.\d+){1,2}\.apk$", RegexOptions.IgnoreCase);
        private static readonly Regex AppSha256Re = new Regex(@"(?<![0-9A-Fa-f])[0-9A-Fa-f]{64}(?![0-9A-Fa-f])");
        private static readonly Regex AppVerRe = new Regex(@"^\d+(\.\d+){1,2}$");

        /// <summary>测试用：从 adb 启动时带 kk_test_version=0.09 之类，当作现在是这个版本（只会让它提示更新到正式发布的版本）。</summary>
        internal static string AppVersionOverride;
        internal static Func<bool> AppCanInstall;          // MainActivity：能不能装 APK（「安装未知应用」有没有允许）
        internal static Action AppOpenInstallPerm;          // MainActivity：打开「安装未知应用」设置
        internal static Action<string> AppLaunchInstall;    // MainActivity：把 APK 交给系统安装
        internal static Action AppUpdateNotify;             // MainActivity：告诉网页检查更新的结果变了

        private static readonly object _auLock = new object();
        private static bool _auLoaded, _auAuto = true;
        private static long _auLastCheck;                   // 上次检查的时间（Unix 毫秒）
        private static string _auNotified = "";             // 已经提示过的新版本号（每个版本只弹一次提示）
        private static Dictionary<string, object> _auInfo;  // 上次检查的结果
        private static int _auBusy;                         // 1 = 正在检查 / 下载
        private static string _auProgress = "", _auReady, _auError = "";
        private static bool _auNeedPerm, _auWantInstall;
        private static HttpClient _auHttp;

        private static string AuPath { get { return Path.Combine(FilesRoot, "app_update.json"); } }
        private static string AuDir { get { return Path.Combine(CacheRoot, "update"); } }

        private static HttpClient AuHttp
        {
            get
            {
                if (_auHttp == null)
                {
                    var h = new Xamarin.Android.Net.AndroidMessageHandler { UseCookies = false, AllowAutoRedirect = true, ConnectTimeout = TimeSpan.FromSeconds(10), ReadTimeout = TimeSpan.FromSeconds(NetStallSeconds) };
                    var c = new HttpClient(h) { Timeout = TimeSpan.FromMinutes(10) };
                    c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "KokomiViewer-UpdateCheck");
                    _auHttp = c;
                }
                return _auHttp;
            }
        }

#if KOKOMI_TEST
        internal const bool AppIsTest = true;
#else
        internal const bool AppIsTest = false;
#endif

        internal static string AppCurrentVersion()
        {
            if (!string.IsNullOrEmpty(AppVersionOverride)) return AppVersionOverride;
            try { return GalContext.PackageManager.GetPackageInfo(GalContext.PackageName, 0).VersionName ?? ""; } catch { return ""; }
        }

        private static long AppVersionCode(PackageInfo pi)
        {
            if (pi == null) return 0;
            return Build.VERSION.SdkInt >= BuildVersionCodes.P ? pi.LongVersionCode : pi.VersionCode;
        }

        internal static string AppBuildTime()
        {
            try
            {
                foreach (var a in typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
                    if (a.Key == "KokomiBuildTime") return a.Value ?? "";
            }
            catch { }
            return "";
        }

        private static int AppCompareVersions(string a, string b)
        {
            var pa = (a ?? "").Trim().TrimStart('v', 'V').Split('.');
            var pb = (b ?? "").Trim().TrimStart('v', 'V').Split('.');
            for (int i = 0; i < Math.Max(pa.Length, pb.Length); i++)
            {
                int x = 0, y = 0;
                if (i < pa.Length) int.TryParse(pa[i], out x);
                if (i < pb.Length) int.TryParse(pb[i], out y);
                if (x != y) return x > y ? 1 : -1;
            }
            return 0;
        }

        private static void AuLoad()
        {
            if (_auLoaded) return;
            _auLoaded = true;
            try
            {
                if (!File.Exists(AuPath)) return;
                var d = NewJson().DeserializeObject(File.ReadAllText(AuPath, Encoding.UTF8)) as Dictionary<string, object>;
                if (d == null) return;
                if (d.TryGetValue("auto_check", out object a) && a is bool ab) _auAuto = ab;
                long.TryParse(GetStr(d, "last_check", "0"), out _auLastCheck);
                _auNotified = GetStr(d, "notified", "");
                if (d.TryGetValue("info", out object inf) && inf is Dictionary<string, object> id) _auInfo = id;
            }
            catch (Exception ex) { LogWarn("读检查更新的设置：" + ex.Message); }
        }

        private static void AuSaveLocked()
        {
            try
            {
                Directory.CreateDirectory(FilesRoot);
                var o = new Dictionary<string, object> { { "auto_check", _auAuto }, { "last_check", _auLastCheck }, { "notified", _auNotified }, { "info", _auInfo } };
                string tmp = AuPath + ".tmp";
                File.WriteAllText(tmp, NewJson().Serialize(o), new UTF8Encoding(false));
                File.Move(tmp, AuPath, true);
            }
            catch (Exception ex) { LogWarn("保存检查更新的设置：" + ex.Message); }
        }

        /// <summary>打开 App / 回到 App 时调用：开着自动检查、离上次检查超过 20 小时就在后台查一次；装好新版后删掉留着的安装包。</summary>
        internal static void AppUpdateAutoCheck(int delayMs)
        {
#if KOKOMI_TEST
            return;   // 测试版不检查更新（正式版的安装包包名不一样，也装不上去）
#endif
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delayMs);
                    AppUpdateCleanup();
                    bool due;
                    lock (_auLock) { AuLoad(); due = _auAuto && Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _auLastCheck) > 20L * 3600 * 1000; }
                    if (due) AppUpdateCheckNow();
                    else if (!string.IsNullOrEmpty(AppVersionOverride)) AppUpdateCheckNow();   // 测试：假装旧版本时马上查
                }
                catch (Exception ex) { LogWarn("自动检查更新：" + ex.Message); }
            });
        }

        /// <summary>cache/update 里版本不比现在新的安装包删掉（装好新版后就用不着了）。</summary>
        private static void AppUpdateCleanup()
        {
            try
            {
                if (_auBusy == 1 || !Directory.Exists(AuDir)) return;
                string cur = AppCurrentVersion();
                foreach (string f in Directory.GetFiles(AuDir))
                {
                    var m = Regex.Match(Path.GetFileName(f), @"-v(\d+(?:\.\d+){1,2})\.apk(\.part)?$", RegexOptions.IgnoreCase);
                    if (!m.Success || m.Groups[2].Success || AppCompareVersions(m.Groups[1].Value, cur) <= 0)
                    {
                        if (f == _auReady) _auReady = null;
                        File.Delete(f);
                    }
                }
            }
            catch { }
        }

        /// <summary>查一次最新版本（先 GitHub，连不上再查 Gitee）。</summary>
        internal static Dictionary<string, object> AppUpdateCheckNow()
        {
#if KOKOMI_TEST
            return new Dictionary<string, object> { { "error", "测试版不检查更新" } };
#endif
            string cur = AppCurrentVersion();
            string ghErr, geErr;
            var res = AppFetchLatest(true, cur, out ghErr);
            if (res == null)
            {
                res = AppFetchLatest(false, cur, out geErr);
                if (res != null && res.ContainsKey("none")) { geErr = "上面还没有这个版本"; res = null; }
                if (res == null)
                {
                    lock (_auLock) { _auError = "连不上 GitHub（" + ghErr + "），Gitee 也连不上（" + geErr + "）"; }
                    LogWarn("检查更新：" + _auError);
                    AppUpdateNotify?.Invoke();
                    return AppAboutStatus();
                }
                res["github_error"] = ghErr;
            }
            lock (_auLock)
            {
                AuLoad();
                AuDropOldReadyLocked(res);
                _auInfo = res; _auError = ""; _auLastCheck = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                AuSaveLocked();
            }
            LogInfo("检查更新：最新 v" + GetStr(res, "latest", "?") + "，当前 v" + cur);
            AppUpdateNotify?.Invoke();
            return AppAboutStatus();
        }

        /// <summary>
        /// 下载好了还没装、又查到了更新的版本：留着的那份作废，点安装时重新下载（以前页面写着新版、装上的却是留着的旧的那份）。
        /// 只在查到的比留着的新时才作废：GitHub 连不上、Gitee 又还没同步时，查到的可能反而更旧。
        /// </summary>
        private static void AuDropOldReadyLocked(Dictionary<string, object> info)
        {
            if (_auReady == null || _auBusy == 1) return;
            var m = Regex.Match(Path.GetFileName(_auReady), @"-v(\d+(?:\.\d+){1,2})\.apk$", RegexOptions.IgnoreCase);
            string latest = GetStr(info, "latest", "");
            if (!m.Success || !AppVerRe.IsMatch(latest) || AppCompareVersions(latest, m.Groups[1].Value) <= 0) return;
            LogInfo("检查更新：留着的 v" + m.Groups[1].Value + " 不是最新的了，安装时重新下载 v" + latest);
            _auReady = null; _auProgress = ""; _auNeedPerm = false; _auWantInstall = false;
        }

        private static string JS(IDictionary d, string k) { return d != null && d.Contains(k) && d[k] != null ? Convert.ToString(d[k], CultureInfo.InvariantCulture) : ""; }

        private static Dictionary<string, object> AppFetchLatest(bool github, string current, out string err)
        {
            err = "";
            string api = github ? "https://api.github.com/repos/" + AppUpdRepo + "/releases/latest" : "https://gitee.com/api/v5/repos/" + AppUpdGitee + "/releases/latest";
            var res = new Dictionary<string, object> { { "current", current }, { "checked_at", DateTime.Now.ToString("yyyy-MM-dd HH:mm") }, { "source", github ? "github" : "gitee" },
                { "page", (github ? AppGithubPage : AppGiteePage) + "/releases" } };
            string json;
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get, api))
                {
                    req.Headers.TryAddWithoutValidation("Accept", github ? "application/vnd.github+json" : "application/json");
                    using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                    using (var resp = AuHttp.SendAsync(req, cts.Token).GetAwaiter().GetResult())
                    {
                        if ((int)resp.StatusCode == 404) { res["ok"] = true; res["newer"] = false; res["none"] = true; return res; }
                        if (!resp.IsSuccessStatusCode) { err = "HTTP " + (int)resp.StatusCode; return null; }
                        json = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    }
                }
            }
            catch (Exception ex)
            {
                LogWarn("检查更新：" + ex.Message);
                err = ex is System.OperationCanceledException ? "超时" : ErrReason(ex);
                if (err.Length == 0) err = "出错了";
                return null;
            }
            IDictionary d;
            try { d = NewJson().DeserializeObject(json) as IDictionary; } catch { d = null; }
            if (d == null || JS(d, "tag_name").Length == 0)
            {
                if (!github && json.Trim() == "null") { res["ok"] = true; res["newer"] = false; res["none"] = true; return res; }
                err = "返回的内容看不懂"; return null;
            }
            string tag = JS(d, "tag_name"), latest = tag.TrimStart('v', 'V'), body = JS(d, "body");
            res["ok"] = true; res["latest"] = latest; res["newer"] = AppVerRe.IsMatch(latest) && AppCompareVersions(latest, current) > 0;
            res["notes"] = body.Length > 3000 ? body.Substring(0, 3000) + "…" : body;
            res["url"] = github ? JS(d, "html_url") : AppGiteePage + "/releases/tag/" + tag;
            res["published"] = github ? JS(d, "published_at") : JS(d, "created_at");
            if (d.Contains("assets") && d["assets"] is IList assets)
                foreach (object o in assets)
                {
                    if (!(o is IDictionary a) || !AppApkRe.IsMatch(JS(a, "name"))) continue;
                    string name = JS(a, "name");
                    long size; long.TryParse(JS(a, "size"), out size);
                    res["asset_name"] = name; res["asset_url"] = JS(a, "browser_download_url"); res["asset_size"] = size; res["digest"] = JS(a, "digest");
                    res["alt_url"] = github ? AppGiteePage + "/releases/download/" + tag + "/" + Uri.EscapeDataString(name)
                                            : AppGithubPage + "/releases/download/" + tag + "/" + Uri.EscapeDataString(name);
                    break;
                }
            if (!(res.ContainsKey("digest") && ((string)res["digest"]).Length > 0))
            {
                var m = AppSha256Re.Match(body);
                if (m.Success) res["digest"] = "sha256:" + m.Value.ToLowerInvariant();
            }
            return res;
        }

        private static bool AppUpdateHostAllowed(string host)
        {
            host = (host ?? "").ToLowerInvariant();
            return host == "github.com" || host.EndsWith(".githubusercontent.com") || host == "gitee.com" || host.EndsWith(".gitee.com");
        }

        /// <summary>「关于」页要显示的全部内容。</summary>
        internal static Dictionary<string, object> AppAboutStatus()
        {
            lock (_auLock)
            {
                AuLoad();
                var info = _auInfo;
                string cur = AppCurrentVersion();
                bool newer = info != null && info.ContainsKey("latest") && AppVerRe.IsMatch(GetStr(info, "latest", "")) && AppCompareVersions(GetStr(info, "latest", ""), cur) > 0;
                return new Dictionary<string, object>
                {
                    { "version", cur }, { "build", AppBuildTime() }, { "auto_check", _auAuto }, { "info", info }, { "newer", newer },
                    { "latest", info != null ? GetStr(info, "latest", "") : "" }, { "notified", _auNotified },
                    { "busy", _auBusy == 1 }, { "progress", _auProgress }, { "error", _auError }, { "ready", _auReady != null && File.Exists(_auReady) },
                    { "need_perm", _auNeedPerm }, { "test", AppIsTest }, { "github", AppGithubPage }, { "gitee", AppGiteePage }, { "pc_github", PcGithubPage }, { "pc_gitee", PcGiteePage }
                };
            }
        }

        internal static Dictionary<string, object> AppUpdateSettings(Dictionary<string, object> b)
        {
            lock (_auLock)
            {
                AuLoad();
                if (b.TryGetValue("auto_check", out object a) && a is bool ab) _auAuto = ab;
                if (b.ContainsKey("notified")) _auNotified = GetStr(b, "notified", "");
                AuSaveLocked();
            }
            return AppAboutStatus();
        }

        /// <summary>下载并安装：已经下载好就直接交给系统安装，否则在后台下载、核对完再安装。</summary>
        internal static Dictionary<string, object> AppUpdateInstall()
        {
            Dictionary<string, object> info;
            lock (_auLock) { AuLoad(); info = _auInfo; }
            if (_auBusy == 1) return AppAboutStatus();
            if (info == null || !AppVerRe.IsMatch(GetStr(info, "latest", "")) || AppCompareVersions(GetStr(info, "latest", ""), AppCurrentVersion()) <= 0)
                return new Dictionary<string, object> { { "error", "没有可以安装的新版本，请先检查更新。" } };
            lock (_auLock) AuDropOldReadyLocked(info);   // 下载期间又查到更新的版本时，下载完留下的也可能是旧的
            if (_auReady != null && File.Exists(_auReady)) { AppTryLaunchInstall(); return AppAboutStatus(); }
            string name = GetStr(info, "asset_name", "");
            var urls = new List<string>();
            foreach (string k in new[] { "asset_url", "alt_url" })
            {
                string u = GetStr(info, k, "");
                if (Uri.TryCreate(u, UriKind.Absolute, out Uri uu) && uu.Scheme == "https" && AppUpdateHostAllowed(uu.Host)) urls.Add(u);
            }
            if (urls.Count == 0 || !AppApkRe.IsMatch(name)) return new Dictionary<string, object> { { "error", "这个版本没有附带安装包，请到发布页手动下载。" } };
            string digest = GetStr(info, "digest", "");
            if (!(digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) && digest.Length == 7 + 64))
                return new Dictionary<string, object> { { "error", "这个版本没有校验码，没法确认下载的文件完整无误，请到发布页手动下载。" } };
            long expect; long.TryParse(GetStr(info, "asset_size", "0"), out expect);
            string latest = GetStr(info, "latest", "");
            if (Interlocked.CompareExchange(ref _auBusy, 1, 0) != 0) return AppAboutStatus();
            _auProgress = "正在下载新版 v" + latest + "…"; _auError = ""; _auNeedPerm = false; _auWantInstall = true;
            Task.Run(() =>
            {
                string fails = "";
                try
                {
                    Directory.CreateDirectory(AuDir);
                    string part = Path.Combine(AuDir, name + ".part"), file = Path.Combine(AuDir, name);
                    for (int i = 0; i < urls.Count; i++)
                    {
                        string where = new Uri(urls[i]).Host.ToLowerInvariant().Contains("gitee") ? "Gitee" : "GitHub";
                        try
                        {
                            long got = AppDownload(urls[i], part, expect, where, latest);
                            if (expect > 0 && got != expect) throw new IOException("下载不完整（" + got + " / " + expect + " 字节）");
                            string hex;
                            using (var sha = SHA256.Create()) using (var fs = File.OpenRead(part)) hex = Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
                            if (hex != digest.Substring(7).ToLowerInvariant()) throw new IOException("校验码对不上，文件可能被改过，已删除");
                            AppCheckApk(part, latest);
                            fails = ""; break;
                        }
                        catch (Exception ex)
                        {
                            string why = ErrReason(ex);
                            fails += (fails.Length > 0 ? "；" : "") + where + "：" + (why.Length > 0 ? why : "没下载成功");
                            LogWarn("下载新版：" + where + " 失败（" + ex.Message + "）");
                            try { File.Delete(part); } catch { }
                        }
                    }
                    if (fails.Length > 0) throw new IOException(fails);
                    File.Move(part, file, true);
                    _auReady = file; _auProgress = "下载完成";
                    LogInfo("检查更新：已下载 " + name);
                }
                catch (Exception ex) { _auError = fails.Length > 0 ? "更新失败：" + fails : ErrText("更新失败", ex); _auProgress = ""; _auWantInstall = false; }
                finally { Interlocked.Exchange(ref _auBusy, 0); }
                if (_auReady != null) AppTryLaunchInstall();
                AppUpdateNotify?.Invoke();
            });
            return AppAboutStatus();
        }

        private static long AppDownload(string url, string part, long expect, string where, string latest)
        {
            long got = 0;
            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            {
                req.Headers.TryAddWithoutValidation("Accept", "application/octet-stream");
                using (var resp = AuHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
                {
                    if (!resp.IsSuccessStatusCode) throw new IOException("网站没有给安装包（HTTP " + (int)resp.StatusCode + "）");
                    var final = resp.RequestMessage?.RequestUri;
                    if (final != null && (final.Scheme != "https" || !AppUpdateHostAllowed(final.Host))) throw new IOException("下载地址被转到了别的网站");
                    string ctype = resp.Content.Headers.ContentType?.MediaType ?? "";
                    if (ctype.StartsWith("text/html", StringComparison.OrdinalIgnoreCase)) throw new IOException("拿到的是网页而不是安装包（可能要求登录）");
                    long total = resp.Content.Headers.ContentLength ?? expect;
                    using (var rs = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
                    using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write))
                    {
                        var buf = new byte[65536];
                        int n;
                        while (true)
                        {
                            try { n = rs.Read(buf, 0, buf.Length); }
                            catch (Exception ex) { LogWarn("下载新版中断：" + ex.Message); throw new IOException("下载到一半断了（" + NetStallSeconds + " 秒没有收到数据，或者网络断开）"); }
                            if (n <= 0) break;
                            fs.Write(buf, 0, n); got += n;
                            if (got > 300L * 1024 * 1024) throw new IOException("文件大得不正常");
                            if (total > 0) _auProgress = "正在从 " + where + " 下载新版 v" + latest + "… " + (got * 100 / total) + "%";
                        }
                    }
                }
            }
            return got;
        }

        /// <summary>核对下载的 APK：包名、版本号是这次要装的，签名和现在装着的这个 App 一样（不一样系统也装不上，提前说清楚）。</summary>
        private static void AppCheckApk(string path, string latest)
        {
            var pm = GalContext.PackageManager;
            var flags = Build.VERSION.SdkInt >= BuildVersionCodes.P ? PackageInfoFlags.SigningCertificates : PackageInfoFlags.Signatures;
            var ap = pm.GetPackageArchiveInfo(path, flags);
            if (ap == null) throw new IOException("下载的文件不是安装包");
            if (ap.PackageName != GalContext.PackageName) throw new IOException("安装包不是这个 App 的");
            if (ap.VersionName != latest) throw new IOException("安装包的版本号（" + ap.VersionName + "）和发布的版本对不上");
            var me = pm.GetPackageInfo(GalContext.PackageName, flags);
            if (AppVersionCode(ap) < AppVersionCode(me)) throw new IOException("安装包比现在装着的还旧");
            string a = AppSignerHash(ap), b = AppSignerHash(me);
            if (a != null && b != null && a != b) throw new IOException("安装包的签名和现在装着的 App 对不上，没有安装。请到发布页看说明；先不要卸载，卸载会丢掉手机上的星标和配对过的电脑");
        }

        private static string AppSignerHash(PackageInfo pi)
        {
            try
            {
                Android.Content.PM.Signature[] sigs = null;
                if (Build.VERSION.SdkInt >= BuildVersionCodes.P) sigs = pi.SigningInfo?.GetApkContentsSigners();
                else sigs = pi.Signatures?.ToArray();
                if (sigs == null || sigs.Length == 0) return null;
                using (var sha = SHA256.Create())
                    return string.Join(",", sigs.Select(s => Convert.ToHexString(sha.ComputeHash(s.ToByteArray()))).OrderBy(x => x));
            }
            catch { return null; }
        }

        /// <summary>下载好了：能装就交给系统安装，还没允许「安装未知应用」就先让网页提示去允许。</summary>
        private static void AppTryLaunchInstall()
        {
            if (_auReady == null || !File.Exists(_auReady)) return;
            bool can = AppCanInstall == null || AppCanInstall();
            if (!can) { _auNeedPerm = true; _auProgress = "下载完成，还要允许本 App「安装未知应用」"; AppUpdateNotify?.Invoke(); return; }
            _auNeedPerm = false; _auWantInstall = false;
            _auProgress = "下载完成，请在系统弹出的窗口里点「安装」/「更新」";
            AppLaunchInstall?.Invoke(_auReady);
        }

        /// <summary>回到 App 时：刚去设置里允许了「安装未知应用」就接着安装。</summary>
        internal static void AppUpdateOnResume()
        {
            if (_auWantInstall && _auNeedPerm && _auReady != null && (AppCanInstall == null || AppCanInstall())) { AppTryLaunchInstall(); AppUpdateNotify?.Invoke(); }
        }

        internal static Dictionary<string, object> AppUpdateApi(string path, Dictionary<string, object> b)
        {
            switch (path)
            {
                case "/api/app/about": return AppAboutStatus();
                case "/api/app/update_check": return AppUpdateCheckNow();
                case "/api/app/update_settings": return AppUpdateSettings(b);
                case "/api/app/update_install": return AppUpdateInstall();
                case "/api/app/install_perm": _auWantInstall = true; AppOpenInstallPerm?.Invoke(); return AppAboutStatus();
            }
            return null;
        }
    }
}
