using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TiefseeFilterApp
{
    /// <summary>
    /// 分享相关：去掉参数再分享、生成小番茄混淆图、相册里的混淆图自动还原（参考电脑版：认出来就显示还原后的样子，分享 / 存的也是还原后的图）。
    /// </summary>
    internal static partial class Program
    {
        /// <summary>
        /// 去掉生成参数：JPEG 按字节删掉 EXIF / XMP / 注释这些段（画质不变）；WebP 动图按块删掉 EXIF / XMP（还是动图）；其它格式解码后把每个颜色的最低一位清掉（RGB 隐写）、
        /// 透明度 254 / 255 一律改成 255（NAI 隐写在透明通道里），重新存成不带任何文字块的 PNG——看起来和原图一样。
        /// 最后再读一遍，还能读出参数就不给（返回 null 和原因），免得以为去掉了其实没去掉。
        /// </summary>
        internal static string StripMetadata(string src, string outDir, string name, out string outName, out string error)
        {
            outName = null; error = null;
            Directory.CreateDirectory(outDir);
            string stem = SafeFileName(Path.GetFileNameWithoutExtension(name ?? "image"));
            if (stem.EndsWith("_无参数", StringComparison.Ordinal)) stem = stem.Substring(0, stem.Length - 4);
            stem += "_无参数";
            byte[] bytes = File.ReadAllBytes(src);
            string outFile;
            try
            {
                // 带旋转标记的 JPEG（手机竖着拍的照片）：删掉 EXIF 段会连旋转标记一起删，分享出去就是横的，所以按标记转正后存成 PNG
                bool rotatedJpeg = bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && ExifOrientation(bytes) is int o && o >= 2 && o <= 8;
                if (bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && !rotatedJpeg)
                {
                    outFile = Path.Combine(outDir, stem + ".jpg");
                    File.WriteAllBytes(outFile, StripJpegSegments(bytes));
                }
                else if (bytes.Length > 3 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F')
                {
                    outFile = Path.Combine(outDir, stem + ".gif");   // GIF 里没有生成参数
                    File.WriteAllBytes(outFile, bytes);
                }
                else if (WebpAnimated(new MemoryStream(bytes, false)))
                {
                    // WebP 动图：解码重存只剩第一帧，所以直接删块。不动的 WebP 仍然解码重存（无损的像素里也可能藏着参数，照抄会留下）
                    outFile = Path.Combine(outDir, stem + ".webp");
                    File.WriteAllBytes(outFile, StripWebpChunks(bytes));
                }
                else
                {
                    int w, h; bool alpha; string why;
                    int[] px = LoadArgbPixels(bytes, true, out w, out h, out alpha, out why);
                    if (px == null) { error = "读不了这张图：" + why; return null; }
                    for (int i = 0; i < px.Length; i++)
                    {
                        int p = px[i], a = (p >> 24) & 0xFF;
                        a = a >= 254 ? 255 : a & 0xFE;
                        px[i] = (a << 24) | (p & 0x00FEFEFE);
                    }
                    outFile = Path.Combine(outDir, stem + ".png");
                    SaveArgbPng(px, w, h, alpha, outFile);
                }
            }
            catch (Exception ex) { error = ErrText("去掉参数失败", ex); return null; }
            MetaResult m = null;
            try { m = ClassifyMetadata(outFile, true, false); } catch { }
            if (m != null && !m.ReadFailed && !string.IsNullOrEmpty(m.Source) && m.Source != "none")
            {
                try { File.Delete(outFile); } catch { }
                error = "去掉以后还能读出参数，为了安全没有分享";
                return null;
            }
            outName = Path.GetFileName(outFile);
            return outFile;
        }

        /// <summary>是不是 WebP 动图（混淆图只能做成不动的，要告诉用户一声）。</summary>
        internal static bool IsAnimWebp(string file)
        {
            try { using (var s = File.OpenRead(file)) return WebpAnimated(s); } catch { return false; }
        }

        /// <summary>生成小番茄混淆图（按 EXIF 转正后再混淆），存成 PNG 返回路径。</summary>
        internal static string MakeScrambledFile(string src, string name, string outDir, out string error)
        {
            error = null;
            int w, h; bool alpha; string why;
            int[] px = LoadArgbPixels(File.ReadAllBytes(src), true, out w, out h, out alpha, out why);
            if (px == null) { error = "没法生成混淆图：" + why; return null; }
            var dst = new int[px.Length];
            TomatoPermute(px, dst, GilbertCurve(w, h), false);
            Directory.CreateDirectory(outDir);
            string stem = SafeFileName(Path.GetFileNameWithoutExtension(name ?? "image"));
            foreach (string suf in new[] { "_已还原", "_无参数" }) if (stem.EndsWith(suf, StringComparison.Ordinal)) stem = stem.Substring(0, stem.Length - suf.Length);
            string outFile = Path.Combine(outDir, stem + "_混淆.png");
            SaveArgbPng(dst, w, h, alpha, outFile);
            return outFile;
        }

        // ---------- 相册里的混淆图（同电脑版）：图库翻到哪一页，后台就检查那一页里没有元数据的图；
        // 认出来以后缩略图、看图、分享都用还原后的样子。结果存 files/gallery_tomato.tsv（可删，删了重新查），还原图存 files/gtomato/ ----------
        private sealed class GalTomatoInfo { public string File; public string Source = "none", Model = "", Prompt = ""; public double Ratio; public bool Manual; }
        private static readonly Dictionary<string, GalTomatoInfo> _galTomato = new Dictionary<string, GalTomatoInfo>(StringComparer.Ordinal);   // 键 → 还原结果（null = 查过，不是）
        private static bool _galTomatoLoaded, _galTomatoReadOk;   // ReadOk = 记录完整读出来了（没读全时不能按它删还原图）
        private static int _galTomatoVersion;
        private static readonly LinkedList<int> _galTomatoQueue = new LinkedList<int>();
        private static readonly HashSet<int> _galTomatoQueued = new HashSet<int>();
        private static bool _galTomatoRunning;

        private static string GalTomatoPath { get { return Path.Combine(FilesRoot, "gallery_tomato.tsv"); } }
        private static string GalTomatoDir { get { return Path.Combine(FilesRoot, "gtomato"); } }
        private static string GalTomatoFileFor(string key)
        {
            using (var md5 = System.Security.Cryptography.MD5.Create())
                return Path.Combine(GalTomatoDir, BitConverter.ToString(md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(key))).Replace("-", "").ToLowerInvariant() + ".png");
        }

        // 调用时已持有 _galTomato 锁
        private static void GalTomatoLoadLocked()
        {
            if (_galTomatoLoaded) return;
            _galTomatoLoaded = true;
            try
            {
                if (!File.Exists(GalTomatoPath)) { _galTomatoReadOk = true; return; }
                foreach (string line in File.ReadAllLines(GalTomatoPath))
                {
                    var f = line.Split('\t');
                    if (f.Length < 2 || f[0].Length == 0) continue;
                    if (f[1] != "1") { _galTomato[f[0]] = null; continue; }
                    string file = GalTomatoFileFor(f[0]);
                    if (!File.Exists(file)) { _galTomato.Remove(f[0]); continue; }   // 还原图被删了：下次重新查
                    var t = new GalTomatoInfo { File = file, Manual = f.Length > 2 && f[2] == "1" };
                    if (f.Length > 5) { t.Source = f[3].Length > 0 ? f[3] : "none"; t.Model = TsvUnesc(f[4]); t.Prompt = TsvUnesc(f[5]); }
                    if (f.Length > 6) double.TryParse(f[6], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out t.Ratio);
                    _galTomato[f[0]] = t;
                }
                _galTomatoReadOk = true;
            }
            catch (Exception ex) { LogWarn("读混淆图记录：" + ex.Message); }
        }

        // 调用时已持有 _galTomato 锁
        private static void GalTomatoSaveLocked(string key, GalTomatoInfo t)
        {
            _galTomato[key] = t;
            _galTomatoVersion++;
            try
            {
                Directory.CreateDirectory(FilesRoot);
                string line = t == null ? key + "\t0" : key + "\t1\t" + (t.Manual ? "1" : "0") + "\t" + t.Source + "\t" + TsvEsc(t.Model) + "\t" + TsvEsc(t.Prompt) + "\t" + t.Ratio.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
                File.AppendAllText(GalTomatoPath, line + "\n");
            }
            catch (Exception ex) { LogWarn("记混淆图：" + ex.Message); }
        }

        private static GalTomatoInfo GalTomatoOf(GalleryItem it)
        {
            if (it == null) return null;
            lock (_galTomato) { GalTomatoLoadLocked(); GalTomatoInfo t; return _galTomato.TryGetValue(GalKey(it), out t) ? t : null; }
        }
        private static bool GalTomatoChecked(GalleryItem it) { lock (_galTomato) { GalTomatoLoadLocked(); return _galTomato.ContainsKey(GalKey(it)); } }
        private static int GalTomatoCount(List<GalleryItem> all) { lock (_galTomato) { GalTomatoLoadLocked(); int n = 0; foreach (var x in all) { GalTomatoInfo t; if (_galTomato.TryGetValue(GalKey(x), out t) && t != null) n++; } return n; } }
        private static int GalTomatoVersion { get { lock (_galTomato) return _galTomatoVersion; } }

        /// <summary>值得检查的图：读完元数据、没有元数据、不是动图、30KB 以上、约 450×450 以上（尺寸未知时照样查）。</summary>
        private static bool GalTomatoCandidate(GalleryItem x) { return x.Checked && x.Source == "none" && GalTomatoMaybe(x); }
        /// <summary>不用读元数据就能判断的那部分（文件大小、尺寸、是不是动图）。</summary>
        private static bool GalTomatoMaybe(GalleryItem x)
        {
            if (x.Anim == 'g' || x.Anim == 'w' || x.Mime == "image/gif" || x.Size < 30 * 1024) return false;
            if (x.W > 0 && x.H > 0 && ((long)x.W * x.H < 200000 || x.W > 4096 || x.H > 4096)) return false;
            return true;
        }

        // 列表里显示过、但当时元数据还没读完的图（新存进相册的图常常这样）：读完元数据再排进混淆检查。
        // 以前直接跳过、之后也不会再排，要点开一次（当场读元数据）才会被查到。
        private static readonly HashSet<int> _galTomatoWaitMeta = new HashSet<int>();

        /// <summary>一张图的元数据刚读完（后台读 / 看图时当场读）：显示过、在等它的话现在排进检查。调用时不要拿着 _galLock。</summary>
        private static void GalTomatoAfterMeta(GalleryItem it)
        {
            bool waited;
            lock (_galTomatoQueue) waited = _galTomatoWaitMeta.Remove(it.Id);
            if (waited) GalQueueTomato(new[] { it });
        }

        /// <summary>这一页里还没查过的图排进后台检查（最新看到的排最前）。</summary>
        private static void GalQueueTomato(IEnumerable<GalleryItem> page)
        {
            var add = new List<int>(); var wait = new List<int>();
            foreach (var x in page)
            {
                if (GalTomatoCandidate(x)) { if (!GalTomatoChecked(x)) add.Add(x.Id); }
                else if (!x.Checked && GalTomatoMaybe(x)) wait.Add(x.Id);   // 元数据还没读完：读完再说
            }
            if (wait.Count > 0)
            {
                lock (_galTomatoQueue) { if (_galTomatoWaitMeta.Count > 5000) _galTomatoWaitMeta.Clear(); foreach (int id in wait) _galTomatoWaitMeta.Add(id); }
                // 刚好在这期间读完的（读完时还不在等的名单里）：现在补上
                foreach (var x in page)
                {
                    if (!x.Checked || !wait.Contains(x.Id)) continue;
                    bool removed; lock (_galTomatoQueue) removed = _galTomatoWaitMeta.Remove(x.Id);
                    if (removed && GalTomatoCandidate(x) && !GalTomatoChecked(x)) add.Add(x.Id);
                }
            }
            if (add.Count == 0) return;
            bool start = false;
            lock (_galTomatoQueue)
            {
                for (int k = add.Count - 1; k >= 0; k--)
                {
                    int id = add[k];
                    if (_galTomatoQueued.Contains(id)) { _galTomatoQueue.Remove(id); _galTomatoQueue.AddFirst(id); continue; }
                    _galTomatoQueued.Add(id); _galTomatoQueue.AddFirst(id);
                }
                while (_galTomatoQueue.Count > 3000) { _galTomatoQueued.Remove(_galTomatoQueue.Last.Value); _galTomatoQueue.RemoveLast(); }
                if (!_galTomatoRunning) { _galTomatoRunning = true; start = true; }
            }
            if (!start) return;
            var th = new System.Threading.Thread(GalTomatoWorker) { IsBackground = true, Priority = System.Threading.ThreadPriority.Lowest, Name = "tomato" };
            th.Start();
        }

        private static void GalTomatoWorker()
        {
            int found = 0, done = 0;
            while (true)
            {
                int id;
                lock (_galTomatoQueue)
                {
                    if (_galTomatoQueue.Count == 0) { _galTomatoRunning = false; break; }
                    id = _galTomatoQueue.First.Value; _galTomatoQueue.RemoveFirst(); _galTomatoQueued.Remove(id);
                }
                try
                {
                    var it = GalGet(id);
                    if (it == null || GalTomatoChecked(it)) continue;
                    done++;
                    if (GalTomatoDetect(it, false) != null) { found++; try { GalNotify?.Invoke(); } catch { } }   // 认出来了：网页马上换成还原后的样子，不用等下一轮查状态
                }
                catch (Exception ex) { LogWarn("检查混淆图：" + ex.Message); }
            }
            if (done > 0) LogInfo("检查混淆图 " + done + " 张，认出 " + found + " 张");
        }

        /// <summary>检查 / 还原一张图并记下结果。force = 手动解混淆（不判断像不像，按更平滑的方向还原）。返回还原结果，不是混淆图返回 null。</summary>
        private static readonly object _galTomatoDetectLock = new object();

        private static GalTomatoInfo GalTomatoDetect(GalleryItem it, bool force)
        {
            // 同一时间只查一张（看图时当场查和后台排队查可能碰上同一张，两边会写同一个还原图文件）
            lock (_galTomatoDetectLock)
            {
                if (!force) { lock (_galTomato) { GalTomatoLoadLocked(); GalTomatoInfo t; if (_galTomato.TryGetValue(GalKey(it), out t)) return t; } }
                return GalTomatoDetectCore(it, force);
            }
        }

        private static GalTomatoInfo GalTomatoDetectCore(GalleryItem it, bool force)
        {
            string key = GalKey(it);
            string src = null, tmp = null;
            if (it.Path.Length > 0) { try { if (File.Exists(it.Path)) using (File.OpenRead(it.Path)) src = it.Path; } catch { } }
            if (src == null) { string name; src = tmp = GalleryFileForShare(it.Id, CacheRoot, out name, true); }
            if (src == null) throw new IOException("读不了这张图");
            string outPng = GalTomatoFileFor(key);
            Directory.CreateDirectory(GalTomatoDir);
            double ratio = 0;
            string restored = null, detail;
            try
            {
                if (!force) restored = TryUndoTomato(src, outPng, out detail);
                else
                {
                    int w, h; bool alpha; string why;
                    int[] px = LoadArgbPixels(File.ReadAllBytes(src), false, out w, out h, out alpha, out why);
                    if (px == null) throw new IOException("没法解混淆：" + why);
                    int dir; string d2;
                    int[] outPx = ForceTomatoPixels(px, w, h, out dir, out ratio, out d2);
                    SaveArgbPng(outPx, w, h, alpha, outPng);
                    restored = outPng;
                }
            }
            finally { if (tmp != null) { try { File.Delete(tmp); } catch { } } }
            if (restored == null) { lock (_galTomato) GalTomatoSaveLocked(key, null); return null; }
            var info = new GalTomatoInfo { File = restored, Ratio = ratio, Manual = force };
            try
            {
                var m = ClassifyMetadata(restored, true, false);   // 还原后可能读得出 NAI 隐写
                if (m != null && !m.ReadFailed) { info.Source = string.IsNullOrEmpty(m.Source) ? "none" : m.Source; info.Model = m.Model ?? ""; info.Prompt = m.Prompt ?? ""; }
            }
            catch { }
            try { File.Delete(GalTomatoThumbPath(it)); } catch { }
            lock (_galTomato) GalTomatoSaveLocked(key, info);
            GalTomatoSync(it);
            return info;
        }

        /// <summary>
        /// 删掉已经没用的还原图：原图删了 / 换了内容的，以及标成「不是混淆图」以后留下的。相册列好、而且和上次不一样时在后台跑一次。
        /// 只有「能看全部照片」时才做（只允许部分照片时，列表里没有的不等于没了）；原图还在手机上、或者那块存储（SD 卡）没插着的不动；
        /// 手动解混淆的不动（自己标的，删了找不回来）。
        /// </summary>
        private static void GalTomatoClean(List<GalleryItem> list)
        {
            var th = new System.Threading.Thread(() =>
            {
                try
                {
                    lock (_galLock) if (_galPerm != "full") return;
                    if (!Directory.Exists(GalTomatoDir)) return;
                    var keys = new HashSet<string>(StringComparer.Ordinal); var paths = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var x in list) { keys.Add(GalKey(x)); if (x.Path.Length > 0) paths.Add(x.Path); }
                    int n = 0; long bytes = 0;
                    lock (_galTomatoDetectLock)   // 正在还原的那张先等它写完、记好
                    lock (_galTomato)
                    {
                        GalTomatoLoadLocked();
                        if (!_galTomatoReadOk) return;
                        foreach (string k in _galTomato.Where(p => p.Value != null && !p.Value.Manual && !keys.Contains(p.Key) && GalPathGone(p.Key, paths)).Select(p => p.Key).ToList()) _galTomato.Remove(k);
                        var used = new HashSet<string>(_galTomato.Where(p => p.Value != null).Select(p => Path.GetFileName(p.Value.File)), StringComparer.Ordinal);
                        foreach (string f in Directory.GetFiles(GalTomatoDir, "*.png"))
                        {
                            if (used.Contains(Path.GetFileName(f))) continue;
                            try { long len = new FileInfo(f).Length; File.Delete(f); n++; bytes += len; } catch { }
                        }
                    }
                    if (n > 0) LogInfo("清掉没用的还原图 " + n + " 张，" + (bytes / 1048576) + " MB");
                }
                catch (Exception ex) { LogWarn("清理还原图：" + ex.Message); }
            }) { IsBackground = true, Priority = System.Threading.ThreadPriority.Lowest, Name = "tomato-clean" };
            th.Start();
        }

        // 键 = 路径|大小|修改时间。同一个路径上已经是另一份内容，或者文件确实不在了（它所在的存储还在）
        private static bool GalPathGone(string key, HashSet<string> paths)
        {
            int b = key.LastIndexOf('|'), a = b > 0 ? key.LastIndexOf('|', b - 1) : -1;
            if (a <= 0 || key[0] != '/') return false;
            string path = key.Substring(0, a);
            if (paths.Contains(path)) return true;
            if (File.Exists(path)) return false;
            var seg = path.Split('/');   // /storage/emulated/0/… 或 /storage/XXXX-XXXX/…
            string root = seg.Length > 4 && seg[2] == "emulated" ? "/" + seg[1] + "/" + seg[2] + "/" + seg[3] : seg.Length > 3 ? "/" + seg[1] + "/" + seg[2] : "";
            return root.Length > 0 && Directory.Exists(root);
        }

        private static string GalTomatoThumbPath(GalleryItem it) { return Path.Combine(CacheRoot, "gthumb", it.Id + "_" + it.Mtime + "_" + it.Size + "_tm.jpg"); }

        /// <summary>混淆图的缩略图：用还原后的图缩小（短边约 360）。</summary>
        private static Stream GalTomatoThumb(GalleryItem it, GalTomatoInfo t)
        {
            string f = GalTomatoThumbPath(it);
            if (File.Exists(f)) return File.OpenRead(f);
            var o = new Android.Graphics.BitmapFactory.Options { InJustDecodeBounds = true };
            Android.Graphics.BitmapFactory.DecodeFile(t.File, o);
            int sample = 1; while (Math.Min(o.OutWidth, o.OutHeight) / (sample * 2) >= 360) sample *= 2;
            var bmp = Android.Graphics.BitmapFactory.DecodeFile(t.File, new Android.Graphics.BitmapFactory.Options { InSampleSize = sample });
            if (bmp == null) return null;
            try
            {
                var ms = new MemoryStream();
                bmp.Compress(Android.Graphics.Bitmap.CompressFormat.Jpeg, 82, ms);
                try { Directory.CreateDirectory(Path.GetDirectoryName(f)); string tmp = f + "." + System.Threading.Thread.CurrentThread.ManagedThreadId + ".tmp"; File.WriteAllBytes(tmp, ms.ToArray()); File.Move(tmp, f, true); } catch { }
                ms.Position = 0;
                return ms;
            }
            finally { bmp.Recycle(); }
        }

        /// <summary>/api/tomato_flags {ids}：这些图里哪些已经认出是混淆图（网页看到 tomato_version 变了时问）。</summary>
        private static Dictionary<string, object> GalTomatoFlags(HashSet<int> ids)
        {
            var hit = new List<int>(); var items = new List<object>();
            foreach (int id in ids) { var it = GalGet(id); if (it == null || GalTomatoOf(it) == null) continue; hit.Add(id); if (it.FromTomato) items.Add(GalTomatoItem(it)); }
            return new Dictionary<string, object> { { "ok", true }, { "ids", hit }, { "items", items } };
        }

        /// <summary>/api/app/tomato {id, force, off}：看图时问这张是不是混淆图；force = 手动解混淆；off = 不当成混淆图了。</summary>
        internal static Dictionary<string, object> GalTomato(int id, bool force, bool off)
        {
            var it = GalGet(id);
            if (it == null) return new Dictionary<string, object> { { "error", "找不到这张图" } };
            string key = GalKey(it);
            if (off)
            {
                lock (_galTomatoDetectLock)
                {
                    lock (_galTomato) GalTomatoSaveLocked(key, null);
                    try { File.Delete(GalTomatoFileFor(key)); } catch { }   // 还原图用不到了（一张好几 MB）；以后再手动解混淆会重新生成
                }
                try { File.Delete(GalTomatoThumbPath(it)); } catch { }
                GalTomatoSync(it);
                return new Dictionary<string, object> { { "tomato", false }, { "item", GalTomatoItem(it) } };
            }
            if (!force)
            {
                lock (_galTomato) { GalTomatoLoadLocked(); GalTomatoInfo t; if (_galTomato.TryGetValue(key, out t)) return TomatoJson(it, t); }
                if (!GalTomatoCandidate(it)) return new Dictionary<string, object> { { "tomato", false } };
            }
            if (it.Mime == "image/gif") return new Dictionary<string, object> { { "error", "GIF 动图没法解混淆" } };
            try { return TomatoJson(it, GalTomatoDetect(it, force)); }
            catch (Exception ex) { return new Dictionary<string, object> { { "error", ex.Message.StartsWith("没法", StringComparison.Ordinal) ? ex.Message : ErrText("解混淆失败", ex) } }; }
        }

        // 参数变了以后的列表项（网页拿来更新这一张）
        private static Dictionary<string, object> GalTomatoItem(GalleryItem it)
        {
            lock (_galLock) return GalItemJson(it, _galStars ?? new Dictionary<string, long>());
        }

        private static Dictionary<string, object> TomatoJson(GalleryItem it, GalTomatoInfo t)
        {
            if (t == null) return new Dictionary<string, object> { { "tomato", false } };
            string family = "";
            if (t.Source != "none") { try { family = ModelFamilyOf(new ImageRecord { source = t.Source, model = t.Model, model_lower = t.Model.ToLowerInvariant(), prompt = t.Prompt }) ?? ""; } catch { } }
            return new Dictionary<string, object> { { "tomato", true }, { "source", t.Source }, { "model", t.Model }, { "family", family }, { "manual", t.Manual }, { "ratio", t.Ratio }, { "item", GalTomatoItem(it) } };
        }
    }
}
