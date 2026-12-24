using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Android.Database;
using Android.Graphics;
using Android.OS;
using Android.Provider;

namespace TiefseeFilterApp
{
    /// <summary>相册里的一张图。Time = 拍摄 / 保存时间（Unix 毫秒），用来排序。</summary>
    internal sealed class GalleryItem
    {
        public int Id;
        public long MediaId;
        public string Path = "", Name = "", Mime = "";
        public long Size, Mtime, Time;
        public int W, H;
        public bool Checked;
        public string Source = "none", Model = "", Prompt = "", PosLower = "", NegLower = "", ModelLower = "", Family = "";
        public string RelPath = "", Bucket = "";   // 相册里的文件夹（Pictures/QQ/ 这种）和它的名字
        public char Anim;                          // 'g' GIF 动图 / 'w' WebP 动图 / '-' 不是 / '\0' 没查
        public int PhVer;                          // 过滤图判断结果按版本缓存（GalleryPh.cs）
        public string PhRule, PhExcRule;
        public bool FromTomato;                    // 来源 / 模型 / 提示词是从还原后的混淆图里读出来的（原文件里没有）
    }

    /// <summary>
    /// 手机相册图库：用系统相册数据库（MediaStore）列出全部图片，后台逐张读生成参数（和电脑版同一套识别代码），
    /// 结果存在 App 自己的文件夹（files/gallery_meta.tsv，可删）。界面是 web/mobile.html（和电脑版「手机访问」同一页），
    /// 网页经 KokomiNative.api 发来和电脑版同名的请求（/api/query、/api/facets…），这里照电脑版的格式回答。
    /// </summary>
    internal static partial class Program
    {
        internal static Context GalContext;
        internal static string FilesRoot = "";
        private static readonly object _galLock = new object();
        private static List<GalleryItem> _gal = new List<GalleryItem>();
        private static Dictionary<int, GalleryItem> _galById = new Dictionary<int, GalleryItem>();
        private static Dictionary<string, string[]> _galCache;      // 路径|大小|修改时间 → 读过的结果
        private static Dictionary<string, long> _galStars;          // 小写路径 → 打星时间（毫秒）
        private static readonly string _galRunId = Guid.NewGuid().ToString("N").Substring(0, 8);
        private static bool _galListing, _galListedOnce;
        private static long _galPrint;   // 上次列出来的图合成的指纹（GalPrintOf），用来看相册有没有变
        private static int _galVersion, _galWatch, _galDone, _galTotal, _galReadToken;
        private static string _galError = "", _galPerm = "unknown";
        private static long _galLastList;
        private static long _galGen = -1;   // 系统相册的变更计数（安卓 11+）：没变就不用重列
        internal static Action GalNotify;   // MainActivity 设置：叫网页马上查一次状态
        private static readonly List<string> _galPendingLines = new List<string>();

        private static string GalCachePath { get { return System.IO.Path.Combine(FilesRoot, "gallery_meta.tsv"); } }
        private static string GalStarsPath { get { return System.IO.Path.Combine(FilesRoot, "gallery_stars.json"); } }
        private static string GalThumbDir { get { return System.IO.Path.Combine(CacheRoot, "gthumb"); } }

        /// <summary>权限变了 / 回到 App 时调用：有权限就重新列一遍相册（很快），没读过的图在后台读。</summary>
        internal static void GalleryRefresh(string perm, bool force)
        {
            lock (_galLock)
            {
                _galPerm = perm;
                if (perm == "denied") { _galError = ""; return; }
                if (_galListing) return;
                // 先看系统的相册变更计数（很快）：变了就马上重列（刚在 QQ 里保存的图回到 App 就能看到），没变就不重列
                // （重列几万张图要一两秒，网页每几秒就会问一次状态）。旧系统（安卓 10 及以前）没有这个计数时按 15 秒一次。
                long gen = GalMediaGeneration();
                if (!force && _galListedOnce && gen >= 0 && gen == _galGen) return;
                long since = System.Environment.TickCount64 - _galLastList;
                if (!force && _galListedOnce && since < (gen < 0 ? 15000 : 3000)) return;   // 别的 App 一直在写文件时计数一直变：最多 3 秒列一次
                _galListing = true;
                _galGen = gen;
            }
            Task.Run(() =>
            {
                try { GalleryList(); }
                // 失败了不能记住这次的变更计数，不然相册下次有变化之前都不会再试，「读取相册失败」一直挂着
                catch (Exception ex) { string why = ErrReason(ex); lock (_galLock) { _galError = "读取相册失败" + (why.Length > 0 ? "：" + why : "") + "，过几秒会自动再试"; _galGen = -1; } LogWarn("列相册：" + ex); }
                finally { lock (_galLock) { _galListing = false; _galLastList = System.Environment.TickCount64; } }
            });
        }

        private static long GalMediaGeneration()
        {
            if (Build.VERSION.SdkInt < BuildVersionCodes.R) return -1;
            try { return MediaStore.GetGeneration(GalContext, MediaStore.VolumeExternalPrimary); } catch { return -1; }
        }

        private static void GalleryList()
        {
            if (_galCache == null) GalLoadCache();
            if (_galStars == null) GalLoadStars();
            var list = new List<GalleryItem>();
            bool listed = false;   // 系统真的给了列表（没给的时候不能当成「图都没了」）
            var cr = GalContext.ContentResolver;
            var projList = new List<string> { "_id", "_data", "_display_name", "_size", "date_modified", "datetaken", "mime_type", "width", "height" };
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Q) { projList.Add("relative_path"); projList.Add("bucket_display_name"); }
            string[] proj = projList.ToArray();
            using (ICursor c = cr.Query(MediaStore.Images.Media.ExternalContentUri, proj, null, null, "date_modified DESC, _id DESC"))
            {
                if (c != null)
                {
                    listed = true;
                    int iId = c.GetColumnIndex("_id"), iData = c.GetColumnIndex("_data"), iName = c.GetColumnIndex("_display_name"), iSize = c.GetColumnIndex("_size"),
                        iMod = c.GetColumnIndex("date_modified"), iTaken = c.GetColumnIndex("datetaken"), iMime = c.GetColumnIndex("mime_type"), iW = c.GetColumnIndex("width"), iH = c.GetColumnIndex("height"),
                        iRel = c.GetColumnIndex("relative_path"), iBucket = c.GetColumnIndex("bucket_display_name");
                    while (c.MoveToNext())
                    {
                        long mid = c.GetLong(iId);
                        if (mid <= 0 || mid > int.MaxValue) continue;
                        var it = new GalleryItem
                        {
                            Id = (int)mid, MediaId = mid,
                            Path = iData >= 0 ? (c.GetString(iData) ?? "") : "",
                            Name = iName >= 0 ? (c.GetString(iName) ?? "") : "",
                            Size = iSize >= 0 ? c.GetLong(iSize) : 0,
                            Mtime = iMod >= 0 ? c.GetLong(iMod) : 0,
                            Mime = iMime >= 0 ? (c.GetString(iMime) ?? "") : "",
                            W = iW >= 0 ? c.GetInt(iW) : 0, H = iH >= 0 ? c.GetInt(iH) : 0
                        };
                        it.RelPath = iRel >= 0 ? (c.GetString(iRel) ?? "") : "";
                        it.Bucket = iBucket >= 0 ? (c.GetString(iBucket) ?? "") : "";
                        if (it.RelPath.Length == 0 && it.Path.Length > 0)
                        {
                            // 安卓 9 及以前没有 relative_path：用文件所在的文件夹
                            string dir = System.IO.Path.GetDirectoryName(it.Path) ?? "";
                            it.RelPath = dir.Replace('\\', '/') + "/";
                            it.Bucket = System.IO.Path.GetFileName(dir);
                        }
                        long taken = iTaken >= 0 ? c.GetLong(iTaken) : 0;
                        it.Time = taken > 0 ? taken : it.Mtime * 1000;
                        string[] row;
                        if (_galCache.TryGetValue(GalKey(it), out row)) { GalApply(it, row[0], row[1], row[2]); GalTomatoApplyLocked(it); }
                        if (it.Mime == "image/gif" || it.Mime == "image/webp") it.Anim = GalAnimOf(it); else it.Anim = '-';
                        list.Add(it);
                    }
                }
            }
            // 时间一样的（连着存的一批）按编号排：不然每次列出来先后都可能不同，网页会以为列表变了
            list.Sort((a, b) => { int d = b.Time.CompareTo(a.Time); return d != 0 ? d : b.Id.CompareTo(a.Id); });
            long print = GalPrintOf(list);
            bool changed;
            lock (_galLock)
            {
                changed = !_galListedOnce || print != _galPrint;   // 以前只看张数和第一张是谁：删一张又放进一张旧的就看不出来
                _galPrint = print;
                bool first = !_galListedOnce;
                _gal = list;
                _galById = list.ToDictionary(x => x.Id);
                _galError = "";
                _galListedOnce = true;
                if (first) _galVersion++; else if (changed) _galWatch++;
            }
            LogInfo("相册：" + list.Count + " 张图");
            if (changed) { try { GalNotify?.Invoke(); } catch { } }   // 第一次列好 / 相册变了：网页马上去取，不用等下一轮
            GalStartReading();
            GalStartSimIndex();   // 参数读完以后接着在后台算相似图指纹（GallerySim.cs）
            GalStartPrmIndex();   // 和过滤图规则要用的尺寸 / 种子 / 软件（GalleryPh.cs）
            if (listed && changed && list.Count > 0) GalTomatoClean(list);   // 删掉已经没用的还原图（AppShare.cs）
        }

        /// <summary>整个相册合成一个数：哪张图多了、少了、改了（编号 / 时间 / 大小）都会变，和先后顺序无关。几万张也不到 1 毫秒。</summary>
        private static long GalPrintOf(List<GalleryItem> list)
        {
            unchecked
            {
                ulong sum = (ulong)list.Count;
                foreach (var it in list)
                {
                    ulong h = 0;
                    foreach (long v in new[] { it.MediaId, it.Mtime, it.Size, it.Time })
                    {
                        h = (h ^ (ulong)v) + 0x9E3779B97F4A7C15UL;
                        h = (h ^ (h >> 30)) * 0xBF58476D1CE4E5B9UL;
                        h = (h ^ (h >> 27)) * 0x94D049BB133111EBUL;
                        h ^= h >> 31;
                    }
                    sum += h;
                }
                return (long)sum;
            }
        }

        private static readonly Dictionary<string, char> _galAnimCache = new Dictionary<string, char>(StringComparer.Ordinal);
        private static char GalAnimOf(GalleryItem it)
        {
            string key = GalKey(it);
            lock (_galAnimCache) { char c; if (_galAnimCache.TryGetValue(key, out c)) return c; }
            char r = '-';
            try
            {
                Stream st = null;
                try
                {
                    if (it.Path.Length > 0 && File.Exists(it.Path)) st = new FileStream(it.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096);
                    else st = GalContext.ContentResolver.OpenInputStream(ContentUris.WithAppendedId(MediaStore.Images.Media.ExternalContentUri, it.MediaId));
                    if (st != null) r = it.Mime == "image/gif" ? (GifHasTwoFramesStream(st) ? 'g' : '-') : (WebpAnimated(st) ? 'w' : '-');
                }
                finally { if (st != null) st.Dispose(); }
            }
            catch { r = '-'; }
            lock (_galAnimCache) _galAnimCache[key] = r;
            return r;
        }

        private static int ReadByteSafe(Stream s) { return s.ReadByte(); }
        private static bool SkipBytes(Stream s, int n) { var b = new byte[Math.Min(n, 4096)]; while (n > 0) { int k = s.Read(b, 0, Math.Min(n, b.Length)); if (k <= 0) return false; n -= k; } return true; }
        private static bool SkipSubBlocks(Stream s) { while (true) { int n = s.ReadByte(); if (n < 0) return false; if (n == 0) return true; if (!SkipBytes(s, n)) return false; } }
        /// <summary>GIF 里有没有第 2 帧（只读到第 2 帧为止）。</summary>
        private static bool GifHasTwoFramesStream(Stream s)
        {
            var h = new byte[13];
            if (s.Read(h, 0, 13) != 13 || h[0] != 'G' || h[1] != 'I' || h[2] != 'F') return false;
            if ((h[10] & 0x80) != 0 && !SkipBytes(s, 3 * (1 << ((h[10] & 7) + 1)))) return false;
            int frames = 0;
            while (true)
            {
                int b = s.ReadByte();
                if (b < 0 || b == 0x3B) return false;
                if (b == 0x21) { if (s.ReadByte() < 0 || !SkipSubBlocks(s)) return false; continue; }
                if (b != 0x2C) return false;
                if (++frames >= 2) return true;
                var d = new byte[9];
                if (s.Read(d, 0, 9) != 9) return false;
                if ((d[8] & 0x80) != 0 && !SkipBytes(s, 3 * (1 << ((d[8] & 7) + 1)))) return false;
                if (s.ReadByte() < 0 || !SkipSubBlocks(s)) return false;
            }
        }
        private static string GalKey(GalleryItem it) { return (it.Path.Length > 0 ? it.Path : "id:" + it.MediaId) + "|" + it.Size + "|" + it.Mtime; }

        private static void GalApply(GalleryItem it, string src, string model, string prompt)
        {
            it.Checked = true;
            it.Source = string.IsNullOrEmpty(src) ? "none" : src;
            it.Model = model ?? ""; it.Prompt = prompt ?? "";
            it.ModelLower = it.Model.ToLowerInvariant();
            string pos = PositivePart(it.Prompt);
            it.PosLower = pos.ToLowerInvariant();
            it.NegLower = it.Prompt.Length > pos.Length ? it.Prompt.Substring(pos.Length).ToLowerInvariant() : "";
            it.Family = "";
            if (it.Source != "none")
            {
                try { it.Family = ModelFamilyOf(new ImageRecord { id = it.Id, path = it.Path, name = it.Name, source = it.Source, model = it.Model, prompt = it.Prompt, model_lower = it.ModelLower }) ?? ""; } catch { }
            }
        }

        /// <summary>混淆图还原后读得出参数：来源 / 模型 / 提示词按还原后的算（筛选、搜索、张数、参数都跟着）；不当成混淆图了就改回无元数据。调用时持有 _galLock。返回有没有变化。</summary>
        private static bool GalTomatoApplyLocked(GalleryItem it)
        {
            var t = GalTomatoOf(it);
            bool has = t != null && t.Source != "none";
            if (has ? it.Source != "none" && !it.FromTomato : !it.FromTomato) return false;
            if (has && it.FromTomato && it.Source == t.Source && it.Model == t.Model && it.Prompt == t.Prompt) return false;
            GalApply(it, has ? t.Source : "none", has ? t.Model : "", has ? t.Prompt : "");
            it.FromTomato = has; it.PhVer = 0;
            return true;
        }

        /// <summary>刚认出混淆图 / 撤销以后调用：用到列表上，并把步数、种子、生成方式这些排进后台读。</summary>
        private static void GalTomatoSync(GalleryItem it)
        {
            bool changed;
            lock (_galLock) { changed = GalTomatoApplyLocked(it); if (changed) _galWatch++; }
            if (!changed) return;
            Interlocked.Increment(ref _galPhVer);
            GalStartPrmIndex();
        }

        /// <summary>缓存的提示词里负向从「[UC] 」行（NAI / ComfyUI）或「Negative prompt:」（WebUI 写法）开始。</summary>
        private static string PositivePart(string p)
        {
            if (string.IsNullOrEmpty(p)) return "";
            int a = p.IndexOf("\n[UC] ", StringComparison.Ordinal); if (p.StartsWith("[UC] ", StringComparison.Ordinal)) a = 0;
            int b = p.IndexOf("\nNegative prompt:", StringComparison.Ordinal);
            int cut = a < 0 ? b : (b < 0 ? a : Math.Min(a, b));
            return cut < 0 ? p : p.Substring(0, cut);
        }

        // ---------- 后台读元数据：新图优先，两个线程 ----------
        private static void GalStartReading()
        {
            List<GalleryItem> todo;
            int token;
            lock (_galLock)
            {
                todo = _gal.Where(x => !x.Checked).ToList();
                _galTotal = _gal.Count; _galDone = _gal.Count - todo.Count;
                token = ++_galReadToken;
            }
            if (todo.Count == 0) return;
            int next = -1, foundSince = 0;
            long lastFlush = System.Environment.TickCount64;
            Action worker = () =>
            {
                while (true)
                {
                    int i = Interlocked.Increment(ref next);
                    if (i >= todo.Count) break;
                    lock (_galLock) { if (token != _galReadToken) return; }
                    var it = todo[i];
                    MetaResult meta = null;
                    try { meta = GalClassify(it); } catch (Exception ex) { LogWarn("读元数据 " + it.Name + "：" + ex.Message); }
                    if (meta == null || meta.ReadFailed) { lock (_galLock) _galDone++; continue; }
                    string src = string.IsNullOrEmpty(meta.Source) ? "none" : meta.Source;
                    lock (_galLock)
                    {
                        GalApply(it, src, meta.Model, meta.Prompt); GalTomatoApplyLocked(it);
                        _galCache[GalKey(it)] = new[] { src, meta.Model ?? "", meta.Prompt ?? "" };
                        _galDone++;
                        _galPendingLines.Add(GalKey(it) + "\t" + src + "\t" + TsvEsc(meta.Model) + "\t" + TsvEsc(meta.Prompt));
                        if (src != "none") foundSince++;
                        if (_galPendingLines.Count >= 60 || System.Environment.TickCount64 - lastFlush > 4000)
                        {
                            GalFlushLocked();
                            lastFlush = System.Environment.TickCount64;
                            if (foundSince > 0) { _galWatch++; foundSince = 0; }
                        }
                    }
                    GalTomatoAfterMeta(it);   // 列表里显示过、在等它读完元数据的图：现在排进混淆检查
                }
            };
            Task.Run(() =>
            {
                var t1 = Task.Run(worker); var t2 = Task.Run(worker);
                try { Task.WaitAll(t1, t2); } catch { }
                lock (_galLock) { GalFlushLocked(); if (foundSince > 0) _galWatch++; }
                LogInfo("相册元数据读完");
            });
        }

        private static MetaResult GalClassify(GalleryItem it)
        {
            if (it.Path.Length > 0)
            {
                try { if (File.Exists(it.Path)) return ClassifyMetadata(it.Path, true, true); } catch (UnauthorizedAccessException) { }
            }
            // 直接读文件不行（只允许了部分照片等）：经系统给的文件描述符读
            var uri = ContentUris.WithAppendedId(MediaStore.Images.Media.ExternalContentUri, it.MediaId);
            using (var pfd = GalContext.ContentResolver.OpenFileDescriptor(uri, "r"))
            {
                if (pfd == null) return null;
                return ClassifyMetadata("/proc/self/fd/" + pfd.Fd, true, true);
            }
        }

        private static string TsvEsc(string s) { return (s ?? "").Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\r", "\\r").Replace("\n", "\\n"); }
        private static string TsvUnesc(string s)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf('\\') < 0) return s ?? "";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch == '\\' && i + 1 < s.Length)
                {
                    char n = s[++i];
                    sb.Append(n == 't' ? '\t' : n == 'n' ? '\n' : n == 'r' ? '\r' : n);
                }
                else sb.Append(ch);
            }
            return sb.ToString();
        }

        private static void GalLoadCache()
        {
            var d = new Dictionary<string, string[]>(StringComparer.Ordinal);
            int lines = 0;
            try
            {
                if (File.Exists(GalCachePath))
                    foreach (string line in File.ReadLines(GalCachePath, Encoding.UTF8))
                    {
                        var p = line.Split('\t');
                        if (p.Length < 4) continue;
                        lines++;
                        d[p[0]] = new[] { p[1], TsvUnesc(p[2]), TsvUnesc(p[3]) };
                    }
            }
            catch (Exception ex) { LogWarn("读相册缓存：" + ex.Message); }
            _galCache = d;
            // 重复的行多了就整理一次（同一张图后写的为准）
            if (lines > d.Count + 200 && lines > d.Count * 13 / 10)
            {
                try
                {
                    string tmp = GalCachePath + ".tmp";
                    File.WriteAllText(tmp, string.Join("\n", d.Select(kv => kv.Key + "\t" + kv.Value[0] + "\t" + TsvEsc(kv.Value[1]) + "\t" + TsvEsc(kv.Value[2]))) + "\n", new UTF8Encoding(false));
                    File.Move(tmp, GalCachePath, true);
                    LogInfo("相册缓存整理：" + lines + " 行 → " + d.Count + " 行");
                }
                catch (Exception ex) { LogWarn("整理相册缓存：" + ex.Message); }
            }
        }

        private static void GalFlushLocked()
        {
            if (_galPendingLines.Count == 0) return;
            try
            {
                Directory.CreateDirectory(FilesRoot);
                File.AppendAllText(GalCachePath, string.Join("\n", _galPendingLines) + "\n", new UTF8Encoding(false));
                _galPendingLines.Clear();
            }
            catch (Exception ex) { LogWarn("写相册缓存：" + ex.Message); }
        }

        // 读不出来时 _galStars 保持 null（不能当成一个星标都没有），下次用到再读；这期间打星标会提示失败
        private static void GalLoadStars()
        {
            IDictionary o;
            if (!KeepRead(GalStarsPath, "星标", out o)) return;
            var d = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (DictionaryEntry e in o) { long v; if (long.TryParse(Convert.ToString(e.Value, CultureInfo.InvariantCulture), out v)) d[Convert.ToString(e.Key)] = v; }
            _galStars = d;
        }

        private static string StarKey(GalleryItem it) { return (it.Path.Length > 0 ? it.Path : "id:" + it.MediaId).ToLowerInvariant(); }
        private static bool IsStarred(GalleryItem it) { return _galStars != null && _galStars.ContainsKey(StarKey(it)); }

        // ---------- 网页的请求（和电脑版同名同格式） ----------
        internal static string GalleryApi(string path, string body)
        {
            string query = "";
            int q = path.IndexOf('?');
            if (q >= 0) { query = path.Substring(q + 1); path = path.Substring(0, q); }
            Dictionary<string, object> b = null;
            if (!string.IsNullOrEmpty(body)) { try { b = NewJson().DeserializeObject(body) as Dictionary<string, object>; } catch { } }
            b = b ?? new Dictionary<string, object>();
            object r;
            switch (path)
            {
                case "/api/m/info":
                    r = new Dictionary<string, object> { { "app", "phone" }, { "version", "" }, { "run_id", _galRunId }, { "library", new Dictionary<string, object> { { "name", "手机相册" }, { "path", "" } } }, { "libraries", new List<object>() }, { "can_switch", false } };
                    break;
                case "/api/scan_status": r = GalStatus(); break;
                case "/api/facets": r = GalFacets(QueryStr(query, "source")); break;
                case "/api/query": r = GalQuery(b); break;
                case "/api/prompt_detail": r = GalDetail(QueryInt(query, "id")); break;
                case "/api/star": r = GalStar(b); break;
                case "/api/tomato_flags": r = GalTomatoFlags(GetIntSet(b, "ids")); break;
                case "/api/ph_switch": r = GalPhSwitch(GetBool(b, "on")); break;
                case "/api/ph_exception": r = GalPhException(GetInt(b, "id", -1), !b.ContainsKey("add") || GetBool(b, "add")); break;
                default: r = new Dictionary<string, object> { { "error", "手机上没有这个功能：" + path } }; break;
            }
            return NewJson().Serialize(r);
        }

        private static string QueryStr(string query, string key)
        {
            foreach (string part in (query ?? "").Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq > 0 && part.Substring(0, eq) == key) return Uri.UnescapeDataString(part.Substring(eq + 1));
            }
            return "";
        }

        private static int QueryInt(string query, string key)
        {
            foreach (string part in (query ?? "").Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq > 0 && part.Substring(0, eq) == key) { int n; if (int.TryParse(part.Substring(eq + 1), out n)) return n; }
            }
            return -1;
        }

        private static Dictionary<string, object> GalStats(List<GalleryItem> all)
        {
            int nai = 0, comfy = 0, other = 0, none = 0, filtered = 0, shown = 0; var gens = new int[GenCodes.Length];
            bool on = GalPhFilterOn;
            foreach (var x in all)
            {
                if (GalPhRuleOf(x) != null) { filtered++; if (on) continue; }   // 总开关打开时命中的图只算在「过滤图」里
                shown++;
                string gc = GalGenOf(x);
                if (!string.IsNullOrEmpty(gc)) for (int i = 0; i < gens.Length; i++) if (gc.IndexOf(GenCodes[i]) >= 0) gens[i]++;
                if (x.Source == "novelai") nai++; else if (x.Source == "comfyui") comfy++; else if (x.Source == "other_ai") other++; else none++;
            }
            var st = new Dictionary<string, object> { { "all", shown }, { "novelai", nai }, { "comfyui", comfy }, { "other_ai", other }, { "none", none }, { "filtered", filtered } };
            for (int i = 0; i < gens.Length; i++) st[GenSourceName(GenCodes[i])] = gens[i];
            return st;
        }

        private static Dictionary<string, object> GalStatus()
        {
            lock (_galLock)
            {
                return new Dictionary<string, object>
                {
                    { "run_id", _galRunId }, { "scanning", _galListing && !_galListedOnce }, { "total", _galTotal }, { "done", _galDone },
                    { "version", _galVersion }, { "watch_version", _galWatch }, { "stats", GalStats(_gal) },
                    { "meta_done", _galDone }, { "meta_total", _galTotal }, { "perm", _galPerm }, { "need_perm", _galPerm == "denied" }, { "error", _galError },
                    { "anim_count", _gal.Count(x => x.Anim == 'g' || x.Anim == 'w') },
                    { "tomato_count", GalTomatoCount(_gal) }, { "tomato_version", GalTomatoVersion },
                    { "ph_filter", GalPhFilterOn }, { "ph_version", GalPhVersion }, { "ph_params_done", _galPrmDone }, { "ph_params_total", _galPrmTotal }, { "ph_params_running", _galPrmRunning }, { "gen_version", GalPhVersion }
                };
            }
        }

        /// <summary>模型 / 文件夹的张数。source = 选着的来源：只数这个来源里的图，和列出来的张数一致（同电脑版）。</summary>
        private static Dictionary<string, object> GalFacets(string source)
        {
            if (string.IsNullOrEmpty(source)) source = "all";
            var fam = new Dictionary<string, int[]>();
            var inSrc = new List<GalleryItem>();
            int starred = 0;
            bool phOn = GalPhFilterOn; char genCode = GenCodeOf(source);
            lock (_galLock)
            {
                foreach (var x in _gal)
                {
                    if (IsStarred(x)) starred++;
                    if (!GalInSource(x, source, genCode, phOn)) continue;
                    inSrc.Add(x);
                    if (x.Source == "none" || string.IsNullOrEmpty(x.Family)) continue;
                    string k = x.Source + "\u0001" + x.Family;
                    int[] c; if (!fam.TryGetValue(k, out c)) fam[k] = c = new int[1];
                    c[0]++;
                }
            }
            var list = new List<object>();
            foreach (var kv in fam)
            {
                var p = kv.Key.Split('\u0001');
                int rank = 50000; try { rank = FamilyRank(p[1]); } catch { }
                list.Add(new Dictionary<string, object> { { "source", p[0] }, { "family", p[1] }, { "count", kv.Value[0] }, { "rank", rank } });
            }
            var folders = new List<object>();
            foreach (var g in inSrc.GroupBy(x => x.RelPath).OrderByDescending(g => g.Count()))
            {
                if (string.IsNullOrEmpty(g.Key)) continue;
                string bucket = g.First().Bucket;
                folders.Add(new Dictionary<string, object> { { "key", g.Key }, { "name", FolderLabel(g.Key, bucket) }, { "path", g.Key.TrimEnd('/') }, { "count", g.Count() } });
            }
            return new Dictionary<string, object> { { "source", source }, { "families", list }, { "starred", starred }, { "folders", folders } };
        }

        /// <summary>常见文件夹换成好认的名字（QQ、微信、截图、相机、下载……），其它用相册里显示的名字。</summary>
        private static string FolderLabel(string rel, string bucket)
        {
            string r = (rel ?? "").ToLowerInvariant();
            string b = string.IsNullOrEmpty(bucket) ? (rel ?? "").TrimEnd('/') : bucket;
            if (r.Contains("/qq") || r.Contains("tencent/qq") || r.StartsWith("pictures/qq") || r.StartsWith("dcim/qq")) return b.Equals("QQ", StringComparison.OrdinalIgnoreCase) ? "QQ" : "QQ（" + b + "）";
            if (r.Contains("weixin") || r.Contains("wechat")) return b.Equals("WeiXin", StringComparison.OrdinalIgnoreCase) || b.Equals("WeChat", StringComparison.OrdinalIgnoreCase) ? "微信" : "微信（" + b + "）";
            if (r.Contains("screenshot")) return "截图";
            if (r.StartsWith("dcim/camera")) return "相机";
            if (r.StartsWith("download")) return "下载";
            if (r.Contains("扣扣米")) return "扣扣米（存到手机的图）";
            return b;
        }

        private static string GetStr(Dictionary<string, object> b, string k, string def) { object v; return b.TryGetValue(k, out v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : def; }
        private static bool GetBool(Dictionary<string, object> b, string k) { object v; return b.TryGetValue(k, out v) && v is bool && (bool)v; }
        private static int GetInt(Dictionary<string, object> b, string k, int def) { int n; return int.TryParse(GetStr(b, k, ""), out n) ? n : def; }
        private static HashSet<int> GetIntSet(Dictionary<string, object> b, string k)
        {
            var s = new HashSet<int>(); object v;
            if (b.TryGetValue(k, out v) && v is IEnumerable e && !(v is string))
                foreach (object o in e) { int n; if (int.TryParse(Convert.ToString(o, CultureInfo.InvariantCulture), out n)) s.Add(n); }
            return s;
        }

        /// <summary>这张图算不算在选着的来源里（列表和张数共用）。调用时要拿着 _galLock。</summary>
        private static bool GalInSource(GalleryItem x, string source, char genCode, bool phOn)
        {
            if (source == "filtered") return GalPhRuleOf(x) != null;
            if (phOn && GalPhRuleOf(x) != null) return false;   // 总开关打开：命中过滤规则的图只在「过滤图」里出现
            if (source == "anim") return x.Anim == 'g' || x.Anim == 'w';
            if (genCode != '\0') { string gc = GalGenOf(x); return gc != null && gc.IndexOf(genCode) >= 0; }
            if (source == "tomato") return GalTomatoOf(x) != null;
            return source == "meta" ? x.Source != "none" : source == "all" || x.Source == source;
        }

        private static Dictionary<string, object> GalQuery(Dictionary<string, object> b)
        {
            string source = GetStr(b, "source", "all"), family = GetStr(b, "family", ""), sort = GetStr(b, "sort", "new");
            string folder = GetStr(b, "subdir", ""), scope = GetStr(b, "prompt_scope", "pos");
            bool famGroup = family.EndsWith("*", StringComparison.Ordinal);
            string famPrefix = famGroup ? family.Substring(0, family.Length - 1) : family;
            bool starOnly = GetBool(b, "starred_only");
            var keep = GetIntSet(b, "keep_ids");
            var terms = ParseSearchTerms(GetStr(b, "prompt", ""));   // 写法和电脑版一样（共用 SearchTerms.cs）
            int page = Math.Max(1, GetInt(b, "page", 1)), size = Math.Max(1, Math.Min(200, GetInt(b, "page_size", 60)));
            int simTo = GetInt(b, "similar_to", -1);
            if (simTo > 0) return GalSimilarQuery(b, simTo, page, size);
            List<GalleryItem> res;
            Dictionary<string, long> stars;
            bool phOn = GalPhFilterOn && !starOnly;   // 自己加了星标的图不受过滤规则影响（同电脑版）
            char genCode = GenCodeOf(source);
            lock (_galLock)
            {
                stars = new Dictionary<string, long>(_galStars ?? new Dictionary<string, long>());   // 拷一份：后面在锁外面读，打星标会同时改原来那份
                res = _gal.Where(x =>
                {
                    if (starOnly && !stars.ContainsKey(StarKey(x)) && !keep.Contains(x.Id)) return false;
                    if (!GalInSource(x, source, genCode, phOn)) return false;
                    if (family.Length > 0)
                    {
                        // 「NAI V5*」= NAI V5 的全部型号（后面必须是空格或括号，所以 V4 不含 V4.5）
                        if (famGroup) { if (!x.Family.StartsWith(famPrefix, StringComparison.Ordinal) || (x.Family.Length > famPrefix.Length && " （(".IndexOf(x.Family[famPrefix.Length]) < 0)) return false; }
                        else if (x.Family != family) return false;
                    }
                    if (folder.Length > 0 && x.RelPath != folder) return false;
                    bool byModel = scope != "neg" && x.ModelLower.Length > 0;   // 模型名也算（同电脑版）；只搜负向时不算
                    if (terms.Count > 0 && !byModel && (scope == "neg" ? x.NegLower.Length == 0 : x.PosLower.Length == 0 && (scope != "all" || x.NegLower.Length == 0))) return false;   // 搜东西时不列没有提示词、也没有模型名的图
                    foreach (var t in terms)
                    {
                        bool hit = (byModel && TermInModel(x.ModelLower, t)) || (scope != "neg" && TermInText(x.PosLower, t, 0, x.PosLower.Length)) || ((scope == "neg" || scope == "all") && TermInText(x.NegLower, t, 0, x.NegLower.Length));
                        if (hit == t.Not) return false;
                    }
                    return true;
                }).ToList();
            }
            Func<GalleryItem, long> starAt = x => { long v; return stars.TryGetValue(StarKey(x), out v) ? v : 0; };
            switch (sort)
            {
                case "old": res.Reverse(); break;
                case "size_desc": res = res.OrderByDescending(x => x.Size).ToList(); break;
                case "size_asc": res = res.OrderBy(x => x.Size).ToList(); break;
                case "star_new": res = res.OrderByDescending(starAt).ToList(); break;
                case "star_old": res = res.OrderBy(x => { long v = starAt(x); return v == 0 ? long.MaxValue : v; }).ToList(); break;
            }
            int pages = Math.Max(1, (res.Count + size - 1) / size);
            int jump = GetInt(b, "jump_id", -1);   // 回到上次看的那张图所在的页（中间新存了图也能找到）
            if (jump > 0) { int at = res.FindIndex(x => x.Id == jump); if (at >= 0) page = at / size + 1; }
            if (page > pages) page = pages;
            var items = new List<object>();
            var pageItems = res.Skip((page - 1) * size).Take(size).ToList();
            GalQueueTomato(pageItems);   // 这一页里没查过的图在后台看是不是混淆图
            foreach (var x in pageItems) items.Add(GalItemJson(x, stars));
            return new Dictionary<string, object> { { "total", res.Count }, { "page", page }, { "pages", pages }, { "page_size", size }, { "run_id", _galRunId }, { "items", items } };
        }

        private static Dictionary<string, object> GalItemJson(GalleryItem x, Dictionary<string, long> stars)
        {
            string pr = x.Prompt.Length > 240 ? x.Prompt.Substring(0, 240) : x.Prompt;
            return new Dictionary<string, object>
            {
                { "id", x.Id }, { "name", x.Name }, { "source", x.Source }, { "model", x.Model }, { "family", x.Family },
                { "date", DateTimeOffset.FromUnixTimeMilliseconds(x.Time).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) },
                { "mtime", x.Mtime }, { "size", x.Size }, { "w", x.W }, { "h", x.H }, { "starred", stars.ContainsKey(StarKey(x)) }, { "prompt", pr }, { "checked", x.Checked },
                { "anim", x.Anim == 'g' ? "gif" : x.Anim == 'w' ? "webp" : "" }, { "folder", FolderLabel(x.RelPath, x.Bucket) }, { "tomato", GalTomatoOf(x) != null },
                { "ph", GalPhRuleOf(x) ?? "" }, { "ph_exc", x.PhExcRule ?? "" }, { "gen", GalGenOf(x) ?? "" }
            };
        }

        /// <summary>找相似图（同电脑版的返回格式：每项带 sim 百分比，目标图 is_target；similar 里写已算好指纹的张数）。</summary>
        private static Dictionary<string, object> GalSimilarQuery(Dictionary<string, object> b, int simTo, int page, int size)
        {
            var target = GalGet(simTo);
            int th = Math.Max(50, Math.Min(100, GetInt(b, "similar_threshold", 90)));
            bool rot = !b.ContainsKey("similar_rot") || GetBool(b, "similar_rot"), flip = !b.ContainsKey("similar_flip") || GetBool(b, "similar_flip");
            bool ok = false; int done = 0, total = 0;
            var found = target == null ? new List<KeyValuePair<GalleryItem, int>>() : GalFindSimilar(target, th, rot, flip, out ok, out done, out total);
            Dictionary<string, long> stars;
            lock (_galLock) stars = new Dictionary<string, long>(_galStars ?? new Dictionary<string, long>());
            int pages = Math.Max(1, (found.Count + size - 1) / size);
            if (page > pages) page = pages;
            var items = new List<object>();
            foreach (var kv in found.Skip((page - 1) * size).Take(size))
            {
                var j = GalItemJson(kv.Key, stars);
                j["sim"] = (int)Math.Round((64 - kv.Value) * 100.0 / 64);
                if (target != null && kv.Key.Id == target.Id) j["is_target"] = true;
                items.Add(j);
            }
            var sim = new Dictionary<string, object>
            {
                { "target_id", simTo }, { "target_name", target != null ? target.Name : "" }, { "ok", ok }, { "threshold", th },
                { "done", done }, { "total", total }, { "running", _galSimRunning }, { "enabled", true }
            };
            return new Dictionary<string, object> { { "total", found.Count }, { "page", page }, { "pages", pages }, { "page_size", size }, { "run_id", _galRunId }, { "items", items }, { "similar", sim } };
        }

        private static GalleryItem GalGet(int id) { lock (_galLock) { GalleryItem v; return _galById.TryGetValue(id, out v) ? v : null; } }
        internal static long GalleryMediaId(int id) { var it = GalGet(id); return it == null ? 0 : it.MediaId; }

        /// <summary>系统删掉（放进相册回收站）以后从列表里拿掉；下次重列相册时系统本来也不会再列出回收站里的图。</summary>
        internal static void GalleryRemoveIds(IEnumerable<int> ids)
        {
            lock (_galLock)
            {
                var set = new HashSet<int>(ids);
                _gal.RemoveAll(x => set.Contains(x.Id));
                foreach (int id in set) _galById.Remove(id);
                _galPrint = GalPrintOf(_gal);   // 自己删的网页已经知道了，等会儿重新列出来不算「又变了」
                _galTotal = _gal.Count; _galDone = Math.Min(_galDone, _galTotal);
            }
        }

        private static Dictionary<string, object> GalDetail(int id)
        {
            var it = GalGet(id);
            if (it == null) return new Dictionary<string, object> { { "error", "找不到这张图，可能已经删掉了" } };
            if (!it.Checked)
            {
                // 还没轮到后台读：现在就读这一张
                try
                {
                    var m = GalClassify(it);
                    if (m != null && !m.ReadFailed)
                        lock (_galLock)
                        {
                            string src = string.IsNullOrEmpty(m.Source) ? "none" : m.Source;
                            GalApply(it, src, m.Model, m.Prompt); GalTomatoApplyLocked(it);
                            if (_galCache != null) _galCache[GalKey(it)] = new[] { src, m.Model ?? "", m.Prompt ?? "" };
                            _galPendingLines.Add(GalKey(it) + "\t" + src + "\t" + TsvEsc(m.Model) + "\t" + TsvEsc(m.Prompt));
                        }
                }
                catch { }
                GalTomatoAfterMeta(it);
            }
            var rec = new ImageRecord { id = it.Id, path = it.Path, name = it.Name, source = it.Source, model = it.Model, prompt = it.Prompt, size = it.Size, model_lower = it.Model.ToLowerInvariant() };
            var itemInfo = new Dictionary<string, object> { { "source", it.Source }, { "model", it.Model }, { "family", it.Family }, { "checked", it.Checked } };
            var tm = GalTomatoOf(it);
            if (tm != null && File.Exists(tm.File)) { rec.path = tm.File; rec.source = tm.Source; rec.model = tm.Model; rec.model_lower = tm.Model.ToLowerInvariant(); rec.prompt = tm.Prompt; }
            if (rec.source == "none") return new Dictionary<string, object> { { "raw", "" }, { "item", itemInfo } };
            var detail = GalReadDetail(it, rec);
            detail["item"] = itemInfo;
            detail["raw"] = rec.prompt ?? "";
            try { detail["tok"] = BuildTokenCounts(rec, detail); } catch (Exception ex) { LogWarn("token 数：" + ex.Message); }
            return detail;
        }

        /// <summary>读一张图的提示词结构和参数表（直接读不了文件时经系统给的文件描述符读）。rec 为空时按相册记录建一个。</summary>
        private static Dictionary<string, object> GalReadDetail(GalleryItem it, ImageRecord rec = null)
        {
            if (rec == null) rec = new ImageRecord { id = it.Id, path = it.Path, name = it.Name, source = it.Source, model = it.Model, prompt = it.Prompt, size = it.Size, model_lower = it.Model.ToLowerInvariant() };
            if (it.FromTomato && rec.path == it.Path) { var tm = GalTomatoOf(it); if (tm != null && File.Exists(tm.File)) rec.path = tm.File; }   // 参数在还原后的图里
            ParcelFileDescriptor pfd = null;
            string keep = rec.path;
            try
            {
                if (rec.path.Length == 0 || !File.Exists(rec.path))
                {
                    pfd = GalContext.ContentResolver.OpenFileDescriptor(ContentUris.WithAppendedId(MediaStore.Images.Media.ExternalContentUri, it.MediaId), "r");
                    if (pfd != null) rec.path = "/proc/self/fd/" + pfd.Fd;
                }
                return BuildPromptDetail(rec);
            }
            finally { if (pfd != null) pfd.Close(); rec.path = keep; }
        }

        private static Dictionary<string, object> GalStar(Dictionary<string, object> b)
        {
            bool on = !b.ContainsKey("starred") || GetBool(b, "starred");
            int n = 0;
            lock (_galLock)
            {
                if (_galStars == null) GalLoadStars();
                if (_galStars == null) return new Dictionary<string, object> { { "error", "存星标的文件现在读不出来，这次没有改动。关掉 App 再打开试试" } };
                var next = new Dictionary<string, long>(_galStars, StringComparer.Ordinal);   // 存下来了才换上：没存成时界面上不能显示成已经改了
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                foreach (int id in GetIntSet(b, "ids"))
                {
                    GalleryItem it; if (!_galById.TryGetValue(id, out it)) continue;
                    if (on) next[StarKey(it)] = now; else next.Remove(StarKey(it));
                    n++;
                }
                if (!KeepWrite(GalStarsPath, "星标", next)) return new Dictionary<string, object> { { "error", "星标没能存下来，看看手机存储空间是不是满了" } };
                _galStars = next;
            }
            return new Dictionary<string, object> { { "ok", true }, { "count", n } };
        }

        // ---------- 缩略图和原图（网页用 <img src> 请求，MainActivity 拦下来交给这里） ----------
        internal static Stream GalleryThumb(int id, out string mime)
        {
            mime = "image/jpeg";
            var it = GalGet(id);
            if (it == null) return null;
            var tm = GalTomatoOf(it);   // 混淆图显示还原后的样子
            if (tm != null && File.Exists(tm.File)) { try { var ts = GalTomatoThumb(it, tm); if (ts != null) return ts; } catch (Exception ex) { LogWarn("混淆图缩略图：" + ex.Message); } }
            string f = System.IO.Path.Combine(GalThumbDir, it.Id + "_" + it.Mtime + "_" + it.Size + ".jpg");
            if (File.Exists(f)) return File.OpenRead(f);
            Bitmap bmp = null;
            try
            {
                var uri = ContentUris.WithAppendedId(MediaStore.Images.Media.ExternalContentUri, it.MediaId);
                if (Build.VERSION.SdkInt >= BuildVersionCodes.Q) bmp = GalContext.ContentResolver.LoadThumbnail(uri, new Android.Util.Size(360, 360), null);
                else
                {
                    var o = new BitmapFactory.Options { InJustDecodeBounds = true };
                    using (var s = GalContext.ContentResolver.OpenInputStream(uri)) BitmapFactory.DecodeStream(s, null, o);
                    int sample = 1; while (Math.Min(o.OutWidth, o.OutHeight) / (sample * 2) >= 360) sample *= 2;
                    using (var s = GalContext.ContentResolver.OpenInputStream(uri)) bmp = BitmapFactory.DecodeStream(s, null, new BitmapFactory.Options { InSampleSize = sample });
                }
                if (bmp == null) return null;
                Directory.CreateDirectory(GalThumbDir);
                var ms = new MemoryStream();
                bmp.Compress(Bitmap.CompressFormat.Jpeg, 82, ms);
                try { string tmp = f + "." + System.Threading.Thread.CurrentThread.ManagedThreadId + ".tmp"; File.WriteAllBytes(tmp, ms.ToArray()); File.Move(tmp, f, true); } catch { }   // 先写临时文件再换名：另一个请求不会读到写了一半的缩略图
                ms.Position = 0;
                return ms;
            }
            catch (Exception ex) { LogWarn("缩略图 " + it.Name + "：" + ex.Message); return null; }
            finally { if (bmp != null) bmp.Recycle(); }
        }

        /// <summary>原图；认出是混淆图的给还原后的 PNG（raw = true 才给原文件）。</summary>
        internal static Stream GalleryImage(int id, out string mime, bool raw = false)
        {
            mime = "image/jpeg";
            var it = GalGet(id);
            if (it == null) return null;
            if (!raw) { var t = GalTomatoOf(it); if (t != null && File.Exists(t.File)) { mime = "image/png"; return File.OpenRead(t.File); } }
            mime = string.IsNullOrEmpty(it.Mime) ? "image/jpeg" : it.Mime;
            try { if (it.Path.Length > 0 && File.Exists(it.Path)) return new FileStream(it.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536); } catch { }
            return GalContext.ContentResolver.OpenInputStream(ContentUris.WithAppendedId(MediaStore.Images.Media.ExternalContentUri, it.MediaId));
        }

        /// <summary>给网页看的大图：HEIC 先转成 JPEG（网页组件不会解，以前有缩略图却点不开），其它和 GalleryImage 一样。分享、保存要发原文件，不能走这里。</summary>
        internal static Stream GalleryImageForWeb(int id, out string mime, bool raw)
        {
            var st = GalleryImage(id, out mime, raw);
            if (st == null) return null;
            bool heic = mime == "image/heic" || mime == "image/heif";
            if (st.CanSeek) { heic = KokomiViewer.MainActivity.SniffMime(st) == "image/heic"; st.Position = 0; }   // 能看文件头就按文件头，不看相册记的类型
            var it = heic ? GalGet(id) : null;
            if (it == null) return st;
            var jpg = HeicToJpeg(() => ImageDecoder.CreateSource(GalContext.ContentResolver, ContentUris.WithAppendedId(MediaStore.Images.Media.ExternalContentUri, it.MediaId)));
            if (jpg == null) return st;   // 转不了就照旧给原文件
            st.Dispose();
            mime = "image/jpeg";
            return jpg;
        }

        private static int _galShareSeq;

        /// <summary>分享相册里的一张图：拷到缓存的分享文件夹（文件名按真实格式改正）再交给别的 App。每次都是单独一个临时文件，用完由调用的人删掉。</summary>
        internal static string GalleryFileForShare(int id, string cacheRoot, out string name, bool raw = false)
        {
            name = "";
            var it = GalGet(id);
            if (it == null) return null;
            name = it.Name;
            if (!raw && GalTomatoOf(it) != null) name = System.IO.Path.GetFileNameWithoutExtension(it.Name) + "_已还原.png";
            string dir = System.IO.Path.Combine(cacheRoot, "work", "gshare");
            Directory.CreateDirectory(dir);
            string tmp = System.IO.Path.Combine(dir, "g_" + it.Id + "_" + Interlocked.Increment(ref _galShareSeq) + ".bin");   // 同一张图连着点几次时各用各的文件，不会互相抢
            string m;
            try { using (var s = GalleryImage(id, out m, raw)) using (var d = File.Create(tmp)) s.CopyTo(d); }
            catch { try { File.Delete(tmp); } catch { } throw; }   // 只有半张的不留着
            return tmp;
        }
    }
}
