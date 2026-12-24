using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Net;
using Android.OS;

namespace TiefseeFilterApp
{
    /// <summary>配对过的电脑：host = 「IP:端口」，token = 电脑发的凭据（只存在 App 自己的文件夹里）。</summary>
    internal sealed class PcLinkInfo
    {
        public string id = "", host = "", name = "", token = "";
        public string pc_id = "";   // 电脑的固定编号（换了 IP 也不变）；旧的配对没有，按电脑名认
        public long added;
    }

    /// <summary>
    /// App 里看电脑上的图库：电脑版打开「手机访问」后，App 在同一个 Wi-Fi 里找到它（问每个地址的 /api/lan/hello），
    /// 用电脑上显示的 6 位配对码配对，拿到凭据存在 files/pc_links.json。之后网页的请求（/api/query、/api/thumb…）由 App 转给电脑，
    /// 界面还是 App 自己带的那一页——不在 App 里打开电脑发来的网页（App 的网页能调用读相册、分享这些功能，不能交给网络上来的内容）。
    /// </summary>
    internal static partial class Program
    {
        private static readonly object _pcLock = new object();
        private static List<PcLinkInfo> _pcLinks;
        private static string _pcCurrent = "phone";   // "phone" 或某台电脑的 id
        private static int _pcSwitchSeq;
        private static HttpClient _pcHttp;
        private const int DefaultLanPort = 18800;
        private static string PcLinksPath { get { return System.IO.Path.Combine(FilesRoot, "pc_links.json"); } }

        // 收着收着没数据了，最多等多久。HttpClient.Timeout 只管到收到回答的开头，后面的内容（原图、安装包）断在一半会一直等下去
        internal const int NetStallSeconds = 30;

        private static HttpClient PcHttp
        {
            get
            {
                if (_pcHttp == null)
                {
                    // 自己带 Cookie 头，不让系统管 Cookie
                    // 用安卓自己的网络组件（.NET 的 SocketsHttpHandler 在 48 个一起找电脑时会被线程池卡住，一个都找不到）；
                    // 连接超时 4 秒：电脑换了地址时，旧地址常常没人应答，早点放弃好去找新地址
                    var h = new Xamarin.Android.Net.AndroidMessageHandler { UseCookies = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(4), ReadTimeout = TimeSpan.FromSeconds(NetStallSeconds) };
                    var c = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(25) };
                    c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "KokomiViewer/1 (Android " + Build.VERSION.Release + "; " + Build.Model + ")");
                    _pcHttp = c;
                }
                return _pcHttp;
            }
        }

        private const string PcUnreachable = "连不上这台电脑：电脑关了、检索器没开、「手机访问」关了，或者手机和电脑不在同一个 Wi-Fi";
        private static bool _pcLinksOk;   // 配对记录读出来了；没读出来时先当没有、不许保存，过几秒再读
        private const string PcLinksUnreadable = "手机上存的配对记录现在读不出来，先别急着重新配对：关掉 App 再打开试试";

        private static void PcLoad()
        {
            if (_pcLinks != null && _pcLinksOk) return;
            IDictionary o;
            _pcLinksOk = KeepRead(PcLinksPath, "已连接的电脑", out o);
            if (!_pcLinksOk) { if (_pcLinks == null) _pcLinks = new List<PcLinkInfo>(); return; }
            var list = new List<PcLinkInfo>();
            string cur = o.Contains("current") ? Convert.ToString(o["current"]) ?? "phone" : "phone";
            if (o.Contains("links") && o["links"] is IEnumerable arr)
                foreach (object x in arr)
                    if (x is IDictionary d)
                        list.Add(new PcLinkInfo { id = S(d, "id"), host = S(d, "host"), name = S(d, "name"), token = S(d, "token"), pc_id = S(d, "pc_id"), added = long.TryParse(S(d, "added"), out long a) ? a : 0 });
            _pcLinks = list;
            _pcCurrent = cur == "phone" || list.Any(l => l.id == cur) ? cur : "phone";
        }

        private static string S(IDictionary d, string k) { return d.Contains(k) && d[k] != null ? Convert.ToString(d[k], CultureInfo.InvariantCulture) : ""; }

        private static bool PcSaveLocked()
        {
            if (!_pcLinksOk) return false;
            return KeepWrite(PcLinksPath, "已连接的电脑", new Dictionary<string, object>
            {
                { "current", _pcCurrent },
                { "links", _pcLinks.Select(l => (object)new Dictionary<string, object> { { "id", l.id }, { "host", l.host }, { "name", l.name }, { "token", l.token }, { "pc_id", l.pc_id }, { "added", l.added } }).ToList() }
            });
        }

        /// <summary>现在看的是哪台电脑；看手机相册时返回 null。</summary>
        internal static PcLinkInfo CurrentPc()
        {
            lock (_pcLock) { PcLoad(); return _pcCurrent == "phone" ? null : _pcLinks.FirstOrDefault(l => l.id == _pcCurrent); }
        }

        // ---------- App 自己的请求：/api/app/... ----------
        internal static string AppApi(string path, string body)
        {
            Dictionary<string, object> b = null;
            if (!string.IsNullOrEmpty(body)) { try { b = NewJson().DeserializeObject(body) as Dictionary<string, object>; } catch { } }
            b = b ?? new Dictionary<string, object>();
            var upd = AppUpdateApi(path, b);   // 关于 / 检查更新（AppUpdate.cs）
            if (upd != null) return NewJson().Serialize(upd);
            object r;
            switch (path)
            {
                case "/api/app/discover": r = PcDiscover(GetStr(b, "host", "")); break;
                case "/api/app/pair": r = PcPair(GetStr(b, "host", ""), GetStr(b, "code", "")); break;
                case "/api/app/pair_ask": r = PcPairAsk(GetStr(b, "host", "")); break;   // 叫电脑弹出配对码窗口
                case "/api/app/source": r = PcSetSource(GetStr(b, "key", "phone")); break;
                case "/api/app/forget": r = PcForget(GetStr(b, "id", "")); break;
                case "/api/app/tomato": r = GalTomato(GetInt(b, "id", -1), GetBool(b, "force"), GetBool(b, "off")); break;   // 相册里的图是不是小番茄混淆图（AppShare.cs）
                default: r = new Dictionary<string, object> { { "error", "不认识的请求：" + path } }; break;
            }
            return NewJson().Serialize(r);
        }

        private static Dictionary<string, object> PcSetSource(string key)
        {
            lock (_pcLock)
            {
                PcLoad();
                if (key != "phone" && !_pcLinks.Any(l => l.id == key)) return new Dictionary<string, object> { { "error", "没有这台电脑" } };
                _pcCurrent = key; _pcSwitchSeq++;
                PcSaveLocked();
            }
            return new Dictionary<string, object> { { "ok", true } };
        }

        private static Dictionary<string, object> PcForget(string id)
        {
            lock (_pcLock)
            {
                PcLoad();
                if (!_pcLinksOk) return new Dictionary<string, object> { { "error", PcLinksUnreadable } };
                _pcLinks = _pcLinks.Where(l => l.id != id).ToList();
                if (_pcCurrent == id) _pcCurrent = "phone";
                _pcSwitchSeq++;
                PcSaveLocked();
            }
            return new Dictionary<string, object> { { "ok", true } };
        }

        /// <summary>「看哪里的图」列表：手机相册 + 配对过的电脑。</summary>
        internal static List<object> PcSources()
        {
            var list = new List<object>();
            lock (_pcLock)
            {
                PcLoad();
                list.Add(new Dictionary<string, object> { { "key", "phone" }, { "kind", "phone" }, { "name", "手机相册" }, { "current", _pcCurrent == "phone" } });
                foreach (var l in _pcLinks)
                    list.Add(new Dictionary<string, object> { { "key", l.id }, { "kind", "pc" }, { "name", "电脑：" + (string.IsNullOrEmpty(l.name) ? l.host : l.name) }, { "host", l.host }, { "current", _pcCurrent == l.id } });
            }
            return list;
        }

        internal static int PcSwitchSeq { get { lock (_pcLock) return _pcSwitchSeq; } }

        /// <summary>网页顶栏和图库下拉用的信息：看手机相册时是手机的，看电脑时是电脑回答的那份，再加上「看哪里的图」列表。</summary>
        /// <summary>手机上装的 Takoma App 的包名（正式版优先），没装返回 null。清单里 queries 写了这两个包名才看得到。</summary>
        internal static string TakomaPackage()
        {
            foreach (string p in new[] { "app.takoma.android", "app.takoma.android.staging" })
            {
                try { if (GalContext != null && GalContext.PackageManager.GetLaunchIntentForPackage(p) != null) return p; } catch { }
            }
            return null;
        }

        internal static string MobileInfoJson(PcLinkInfo pc)
        {
            Dictionary<string, object> d = null;
            string txt = pc == null ? GalleryApi("/api/m/info", null) : PcApi(pc, "/api/m/info", null);
            try { d = NewJson().DeserializeObject(txt) as Dictionary<string, object>; } catch { }
            d = d ?? new Dictionary<string, object>();
            d["app"] = pc == null ? "phone" : "pc";
            d["in_app"] = true;
            d["sources"] = PcSources();
            d["takoma"] = TakomaPackage() != null;
            if (pc != null && _pcRelocNote != null) { d["relocated"] = _pcRelocNote; _pcRelocNote = null; }   // 装了 Takoma App 才显示「导入到 Takoma」
            if (pc != null)
            {
                d["remote"] = true; d["pc_id"] = pc.id; d["pc_host"] = pc.host; d["pc_name"] = pc.name;
                if (!d.ContainsKey("library")) d["library"] = new Dictionary<string, object> { { "name", "电脑：" + pc.name }, { "path", "" } };
            }
            return NewJson().Serialize(d);
        }

        // ---------- 在同一个 Wi-Fi 里找开着「手机访问」的电脑 ----------
        /// <summary>手机的局域网 IPv4 地址（Wi-Fi / 有线）。</summary>
        private static string MyLanIp()
        {
            try
            {
                var cm = (ConnectivityManager)GalContext.GetSystemService(Context.ConnectivityService);
                var lp = cm.GetLinkProperties(cm.ActiveNetwork);
                if (lp != null)
                    foreach (var la in lp.LinkAddresses)
                        if (la.Address is Java.Net.Inet4Address) return la.Address.HostAddress;
            }
            catch (Exception ex) { LogWarn("读手机 IP：" + ex.Message); }
            return null;
        }

        private static Dictionary<string, object> PcDiscover(string manual)
        {
            var found = new List<object>();
            string my = MyLanIp();
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(manual)) candidates.Add(NormalizeHost(manual));
            else
            {
                if (my == null) return new Dictionary<string, object> { { "error", "手机现在没连 Wi-Fi" }, { "found", found } };
                string pre = my.Substring(0, my.LastIndexOf('.') + 1);
                for (int i = 1; i < 255; i++) { string ip = pre + i; if (ip != my) candidates.Add(ip + ":" + DefaultLanPort); }
            }
            found.AddRange(PcScan(candidates));
            List<PcLinkInfo> links;
            lock (_pcLock) { PcLoad(); links = _pcLinks.ToList(); }
            foreach (Dictionary<string, object> f in found)
            {
                string h = Convert.ToString(f["host"]), pid = Convert.ToString(f["pc_id"]);
                f["paired"] = links.Any(l => l.host == h || (pid.Length > 0 && l.pc_id == pid));
            }
            return new Dictionary<string, object> { { "found", found }, { "my_ip", my ?? "" } };
        }

        /// <summary>
        /// 挨个问这些地址的 /api/lan/hello（先试能不能连上端口，最多 48 个一起问），返回开着「手机访问」的电脑。
        /// 全程异步等待、不占着线程：以前每个地址都用一个线程干等，线程池被占满后，连上了的那台电脑的回答也没线程处理，时灵时不灵。
        /// </summary>
        private static List<Dictionary<string, object>> PcScan(List<string> candidates, string helloQuery = "")
        {
            return PcScanAsync(candidates, helloQuery).GetAwaiter().GetResult();
        }

        private static async Task<List<Dictionary<string, object>>> PcScanAsync(List<string> candidates, string helloQuery)
        {
            var bag = new System.Collections.Concurrent.ConcurrentBag<Dictionary<string, object>>();
            var gate = new SemaphoreSlim(48);
            int connectMs = candidates.Count == 1 ? 3000 : 800;
            var tasks = candidates.Select(async host =>
            {
                await gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    int colon = host.LastIndexOf(':');
                    string ip = host.Substring(0, colon); int port = int.Parse(host.Substring(colon + 1));
                    using (var tc = new TcpClient())
                    using (var cts0 = new CancellationTokenSource(connectMs))
                    {
                        try { await tc.ConnectAsync(ip, port, cts0.Token).ConfigureAwait(false); } catch { return; }
                        if (!tc.Connected) return;
                    }
                    using (var cts = new CancellationTokenSource(3000))
                    {
                        var resp = await PcHttp.GetAsync("http://" + host + "/api/lan/hello" + helloQuery, cts.Token).ConfigureAwait(false);
                        string txt = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        var d = NewJson().DeserializeObject(txt) as Dictionary<string, object>;
                        if (d != null && GetStr(d, "app", "") == "kokomi")
                            bag.Add(new Dictionary<string, object> { { "host", host }, { "name", GetStr(d, "name", host) }, { "version", GetStr(d, "version", "") }, { "pc_id", GetStr(d, "pc_id", "") }, { "proof", GetStr(d, "proof", "") } });
                    }
                }
                catch { }
                finally { gate.Release(); }
            }).ToList();
            await Task.WhenAll(tasks).ConfigureAwait(false);
            return bag.OrderBy(x => Convert.ToString(x["host"])).ToList();
        }

        private static string Sha256HexLower(string s)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(s ?? ""))).Replace("-", "").ToLowerInvariant();
        }
        private static string HmacSha256HexLower(string key, string data)
        {
            using (var h = new System.Security.Cryptography.HMACSHA256(Encoding.UTF8.GetBytes(key ?? "")))
                return BitConverter.ToString(h.ComputeHash(Encoding.UTF8.GetBytes(data ?? ""))).Replace("-", "").ToLowerInvariant();
        }

        // ---------- 电脑换了 IP 地址：自动找回来 ----------
        private static readonly object _pcRelocLock = new object();
        private static long _pcRelocFailAt;
        private static string _pcRelocNote;

        /// <summary>
        /// 连不上电脑时调用：在手机现在所在的网段里找同一台电脑（有固定编号按编号认，旧配对按电脑名认），找到就改用新地址（凭据不变，不用重新配对）。
        /// 同一时间只找一次，别的请求等结果；没找到的话 30 秒内不再找。返回 true = 地址换了，可以重试。
        /// </summary>
        private static bool PcRelocate(PcLinkInfo pc, string failedHost)
        {
            lock (_pcRelocLock)
            {
                if (pc.host != failedHost) return true;   // 别的请求刚找到了新地址
                long now = System.Environment.TickCount64;
                if (now - _pcRelocFailAt < 30000) return false;
                string my = MyLanIp();
                if (my == null) { _pcRelocFailAt = now; return false; }
                string pre = my.Substring(0, my.LastIndexOf('.') + 1);
                var ports = new List<int> { DefaultLanPort };
                int colon = failedHost.LastIndexOf(':'), oldPort;
                if (colon > 0 && int.TryParse(failedHost.Substring(colon + 1), out oldPort) && oldPort != DefaultLanPort) ports.Insert(0, oldPort);
                var candidates = new List<string>();
                foreach (int port in ports) for (int i = 1; i < 255; i++) { string ip = pre + i; if (ip != my) candidates.Add(ip + ":" + port); }
                var sw = System.Diagnostics.Stopwatch.StartNew();
                // 要对方证明自己是配对过的那台电脑（用凭据指纹给随机数签名），不然局域网里谁都能冒充它骗走凭据
                string fp = Sha256HexLower(pc.token), nonce = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                var found = PcScan(candidates, "?nonce=" + nonce + "&dev=" + Sha256HexLower("id:" + fp));
                string expect = HmacSha256HexLower(fp, "kokomi-hello:" + nonce);
                Dictionary<string, object> match = null;
                foreach (var f in found)
                {
                    string pid = Convert.ToString(f["pc_id"]), nm = Convert.ToString(f["name"]);
                    if (!(pc.pc_id.Length > 0 ? pid == pc.pc_id : nm == pc.name)) continue;
                    if (Convert.ToString(f["proof"]) != expect) { LogWarn("找到自称是「" + pc.name + "」的 " + f["host"] + "，但它证明不了自己是配对过的那台，不连"); continue; }
                    match = f; break;
                }
                string newHost = match == null ? null : Convert.ToString(match["host"]);
                if (newHost == null || newHost == failedHost)
                {
                    _pcRelocFailAt = System.Environment.TickCount64;
                    LogInfo("连不上电脑 " + failedHost + "，在 " + pre + "* 里没找到它（找了 " + sw.ElapsedMilliseconds + "ms）");
                    return false;
                }
                lock (_pcLock)
                {
                    pc.host = newHost;
                    if (pc.pc_id.Length == 0) pc.pc_id = Convert.ToString(match["pc_id"]);
                    PcSaveLocked();
                }
                _pcRelocNote = failedHost + " → " + newHost;
                LogInfo("电脑换了地址：" + _pcRelocNote + "（找了 " + sw.ElapsedMilliseconds + "ms）");
                return true;
            }
        }

        private static string NormalizeHost(string s)
        {
            s = (s ?? "").Trim();
            if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) s = s.Substring(7);
            int slash = s.IndexOf('/'); if (slash >= 0) s = s.Substring(0, slash);
            if (s.IndexOf(':') < 0) s += ":" + DefaultLanPort;
            return s;
        }

        /// <summary>叫电脑弹出配对码窗口（电脑 v1.50 起有）。旧电脑回答 401 / 403 → old = true，网页提示去「手机访问」里看。</summary>
        private static Dictionary<string, object> PcPairAsk(string host)
        {
            host = NormalizeHost(host);
            if (!System.Text.RegularExpressions.Regex.IsMatch(host, @"^\d{1,3}(\.\d{1,3}){3}:\d{1,5}$")) return new Dictionary<string, object> { { "error", "地址不对" } };
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Post, "http://" + host + "/api/lan/pair_ask") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                var resp = PcHttp.SendAsync(req).GetAwaiter().GetResult();
                int status = (int)resp.StatusCode;
                string txt = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                var d = NewJson().DeserializeObject(txt) as Dictionary<string, object>;
                if (d != null && d.ContainsKey("ok")) return new Dictionary<string, object> { { "ok", true } };
                if (status == 401 || status == 403 || status == 404) return new Dictionary<string, object> { { "old", true } };
                return new Dictionary<string, object> { { "error", d != null ? GetStr(d, "error", "电脑没有弹出配对码") : "电脑没有弹出配对码" } };
            }
            catch (Exception ex) { LogWarn("请求配对：" + ex.Message); return new Dictionary<string, object> { { "error", PcUnreachable } }; }
        }

        private static Dictionary<string, object> PcPair(string host, string code)
        {
            host = NormalizeHost(host);
            if (!System.Text.RegularExpressions.Regex.IsMatch(host, @"^\d{1,3}(\.\d{1,3}){3}:\d{1,5}$")) return new Dictionary<string, object> { { "error", "地址不对，要写成 192.168.1.5 这样的 IP 地址" } };
            lock (_pcLock) { PcLoad(); if (!_pcLinksOk) return new Dictionary<string, object> { { "error", PcLinksUnreadable } }; }
            string txt;
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Post, "http://" + host + "/api/lan/pair")
                {
                    Content = new StringContent(NewJson().Serialize(new Dictionary<string, object> { { "code", code ?? "" }, { "want_token", true } }), Encoding.UTF8, "application/json")
                };
                var resp = PcHttp.SendAsync(req).GetAwaiter().GetResult();
                txt = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex) { LogWarn("配对：" + ex.Message); return new Dictionary<string, object> { { "error", PcUnreachable } }; }
            var d = NewJson().DeserializeObject(txt) as Dictionary<string, object>;
            if (d == null) return new Dictionary<string, object> { { "error", "电脑的回答读不懂" } };
            if (d.ContainsKey("error")) return new Dictionary<string, object> { { "error", GetStr(d, "error", "配对失败") } };
            string token = GetStr(d, "token", "");
            if (token.Length < 20) return new Dictionary<string, object> { { "error", "电脑没有给凭据：电脑上的扣扣米原图检索器可能太旧，先升级" } };
            lock (_pcLock)
            {
                PcLoad();
                string pcId = GetStr(d, "pc_id", "");
                var list = _pcLinks.Where(l => l.host != host && (pcId.Length == 0 || l.pc_id != pcId)).ToList();
                var link = new PcLinkInfo { id = Guid.NewGuid().ToString("N").Substring(0, 8), host = host, name = GetStr(d, "name", host), token = token, pc_id = pcId, added = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                list.Add(link);
                _pcLinks = list; _pcCurrent = link.id; _pcSwitchSeq++;
                if (!PcSaveLocked()) return new Dictionary<string, object> { { "ok", true }, { "warn", "配对成功，但是记录没能存下来（手机存储空间可能满了），下次打开 App 要重新配对" } };
            }
            return new Dictionary<string, object> { { "ok", true } };
        }

        // ---------- 把网页的请求转给电脑 ----------
        private static HttpRequestMessage PcRequest(PcLinkInfo pc, string pathAndQuery, string body)
        {
            var req = new HttpRequestMessage(string.IsNullOrEmpty(body) ? HttpMethod.Get : HttpMethod.Post, "http://" + pc.host + pathAndQuery);
            req.Headers.TryAddWithoutValidation("Cookie", "kk_lan=" + pc.token);
            if (!string.IsNullOrEmpty(body)) req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            return req;
        }

        /// <summary>转发一个 JSON 请求，回答原样（文字）交给网页，网页自己 JSON.parse。</summary>
        internal static string PcApi(PcLinkInfo pc, string pathAndQuery, string body) { return PcApi(pc, pathAndQuery, body, false); }

        private static string PcApi(PcLinkInfo pc, string pathAndQuery, string body, bool retried)
        {
            string host = pc.host;
            try
            {
                var resp = PcHttp.SendAsync(PcRequest(pc, pathAndQuery, body)).GetAwaiter().GetResult();
                if ((int)resp.StatusCode == 401)
                    return NewJson().Serialize(new Dictionary<string, object> { { "error", "电脑上已经删掉了这台手机的配对，请重新连接这台电脑" }, { "need_pair", true }, { "host", pc.host } });
                string txt = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (!txt.TrimStart().StartsWith("{", StringComparison.Ordinal))
                    return NewJson().Serialize(new Dictionary<string, object> { { "error", "电脑回答：" + (txt.Length > 120 ? txt.Substring(0, 120) : txt) } });
                return txt;
            }
            catch (Exception ex)
            {
                if (!retried && PcRelocate(pc, host)) return PcApi(pc, pathAndQuery, body, true);   // 电脑换了地址：找到了就用新地址再试一次
                return NewJson().Serialize(new Dictionary<string, object> { { "error", "连不上电脑（" + pc.host + "）：电脑关了、检索器没开、「手机访问」关了，或者手机和电脑不在同一个 Wi-Fi" }, { "offline", true }, { "detail", ex.Message } });
            }
        }

        /// <summary>缩略图 / 原图：从电脑取来交给网页的 &lt;img&gt;。</summary>
        internal static Stream PcStream(PcLinkInfo pc, string pathAndQuery, out string mime, out string fileName) { return PcStream(pc, pathAndQuery, out mime, out fileName, false); }

        private static Stream PcStream(PcLinkInfo pc, string pathAndQuery, out string mime, out string fileName, bool retried)
        {
            mime = "image/jpeg"; fileName = "";
            string host = pc.host;
            try
            {
                var resp = PcHttp.SendAsync(PcRequest(pc, pathAndQuery, null), HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                if (!resp.IsSuccessStatusCode) { resp.Dispose(); return null; }
                if (resp.Content.Headers.ContentType != null) mime = resp.Content.Headers.ContentType.MediaType ?? mime;
                var cd = resp.Content.Headers.ContentDisposition;
                if (cd != null) fileName = (cd.FileNameStar ?? cd.FileName ?? "").Trim('"');
                return new NetBodyStream(resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult(), resp);
            }
            catch (Exception ex)
            {
                if (!retried && PcRelocate(pc, host)) return PcStream(pc, pathAndQuery, out mime, out fileName, true);
                LogWarn("从电脑取图：" + ex.Message); return null;
            }
        }

        /// <summary>
        /// 从网络收内容的流：收到一半断了 / 一直没数据时，改成抛 Java 的 IOException——网页的图片由系统的 WebView 读，
        /// 它只认这一种「读失败」（当成图片没载出来），别的异常会让整个 App 退出。
        /// </summary>
        private sealed class NetBodyStream : Stream
        {
            private readonly Stream _s; private readonly IDisposable _owner;
            public NetBodyStream(Stream s, IDisposable owner) { _s = s; _owner = owner; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                try { return _s.Read(buffer, offset, count); }
                catch (Java.IO.IOException) { throw; }
                catch (Exception ex) { throw new Java.IO.IOException(ex.Message); }
            }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
            protected override void Dispose(bool disposing)
            {
                if (disposing) { try { _s.Dispose(); } catch { } try { _owner.Dispose(); } catch { } }
                base.Dispose(disposing);
            }
        }

        /// <summary>把电脑上的一张原图下到缓存（分享 / 保存到相册 / 拿去「看参数」用）。</summary>
        internal static string PcDownloadImage(PcLinkInfo pc, int id, string cacheRoot, out string name)
        {
            string mime;
            using (var s = PcStream(pc, "/api/img?id=" + id + "&par=1&dl=1", out mime, out name))
            {
                if (s == null) return null;
                string dir = System.IO.Path.Combine(cacheRoot, "work", "pcimg");
                Directory.CreateDirectory(dir);
                string f = System.IO.Path.Combine(dir, "pc_" + id + "_" + Interlocked.Increment(ref _galShareSeq) + ".bin");   // 每次单独一个文件，用完由调用的人删掉
                try { using (var d = File.Create(f)) s.CopyTo(d); }
                catch (Java.IO.IOException ex)
                {
                    try { File.Delete(f); } catch { }   // 只有半张的图不留着
                    LogWarn("从电脑取原图：" + ex.Message);
                    throw new IOException("从电脑取图取到一半断了，看看手机和电脑的网络，再试一次");
                }
                catch { try { File.Delete(f); } catch { } throw; }
                if (string.IsNullOrEmpty(name)) name = "image_" + id;
                return f;
            }
        }
    }
}
