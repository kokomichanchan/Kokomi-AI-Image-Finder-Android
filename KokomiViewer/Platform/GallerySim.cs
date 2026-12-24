using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Provider;

namespace TiefseeFilterApp
{
    /// <summary>
    /// 手机相册的「找相似图」：和电脑版同一种指纹（src\SimHash.cs：32×32 灰度 → pHash + dHash，可找转过 / 翻转过的）。
    /// 灰度图用系统已经做好的缩略图缩出来（很快，不读原图）。相册列好、参数读完以后后台最低优先级慢慢算，新的先算；
    /// 结果存 files/gallery_hashes.tsv（键\tpHash\tdHash，读不出来记 x；可删，删了重新算）。找的时候目标图没算过就当场算。
    /// </summary>
    internal static partial class Program
    {
        private static string GalSimPath { get { return System.IO.Path.Combine(FilesRoot, "gallery_hashes.tsv"); } }
        private static readonly object _galSimLock = new object();
        private static Dictionary<string, ulong[]> _galSimStore;    // 键 → {p, d}；null = 读不出来（这次打开 App 不再试）
        private static readonly List<string> _galSimPending = new List<string>();
        private static int _galSimToken;
        private static volatile bool _galSimRunning;

        private static void GalSimLoadLocked()
        {
            if (_galSimStore != null) return;
            _galSimStore = new Dictionary<string, ulong[]>(StringComparer.Ordinal);
            try
            {
                if (!File.Exists(GalSimPath)) return;
                var fails = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (string line in File.ReadAllLines(GalSimPath))
                {
                    var f = line.Split('\t');
                    if (f.Length < 2 || f[0].Length == 0) continue;
                    ulong p, d;
                    if (f[1] == "x") { int k; fails.TryGetValue(f[0], out k); fails[f[0]] = k + 1; }
                    else if (f.Length >= 3 && ulong.TryParse(f[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out p) && ulong.TryParse(f[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out d))
                        _galSimStore[f[0]] = new[] { p, d };
                }
                // 读不出来可能只是当时系统忙 / 图还没写完：每次打开 App 再试一次，三次都不行才不再试（以前失败一次就永远找不到这张）
                foreach (var kv in fails) if (kv.Value >= 3 && !_galSimStore.ContainsKey(kv.Key)) _galSimStore[kv.Key] = null;
            }
            catch (Exception ex) { LogWarn("读相似图指纹：" + ex.Message); }
        }

        private static void GalSimFlushLocked()
        {
            if (_galSimPending.Count == 0) return;
            try { Directory.CreateDirectory(FilesRoot); File.AppendAllText(GalSimPath, string.Join("\n", _galSimPending) + "\n"); }
            catch (Exception ex) { LogWarn("存相似图指纹：" + ex.Message); }
            _galSimPending.Clear();
        }

        /// <summary>系统缩略图缩成 32×32 灰度（不保持比例，指纹本来就按 32×32 算）。</summary>
        private static byte[] GalGray32(GalleryItem it)
        {
            Bitmap bmp = null, small = null;
            try
            {
                var uri = ContentUris.WithAppendedId(MediaStore.Images.Media.ExternalContentUri, it.MediaId);
                if (Build.VERSION.SdkInt >= BuildVersionCodes.Q) bmp = GalContext.ContentResolver.LoadThumbnail(uri, new Android.Util.Size(128, 128), null);
                else
                {
                    var o = new BitmapFactory.Options { InJustDecodeBounds = true };
                    using (var s = GalContext.ContentResolver.OpenInputStream(uri)) BitmapFactory.DecodeStream(s, null, o);
                    int sample = 1; while (Math.Min(o.OutWidth, o.OutHeight) / (sample * 2) >= 128) sample *= 2;
                    using (var s = GalContext.ContentResolver.OpenInputStream(uri)) bmp = BitmapFactory.DecodeStream(s, null, new BitmapFactory.Options { InSampleSize = sample });
                }
                if (bmp == null) return null;
                small = Bitmap.CreateScaledBitmap(bmp, SimHashSide, SimHashSide, true);
                var px = new int[SimHashSide * SimHashSide];
                small.GetPixels(px, 0, SimHashSide, 0, 0, SimHashSide, SimHashSide);
                var g = new byte[px.Length];
                for (int i = 0; i < px.Length; i++) { int c = px[i]; g[i] = (byte)((((c >> 16) & 255) * 299 + ((c >> 8) & 255) * 587 + (c & 255) * 114) / 1000); }
                return g;
            }
            catch { return null; }
            finally { if (small != null && small != bmp) small.Recycle(); if (bmp != null) bmp.Recycle(); }
        }

        /// <summary>这张图的指纹：先查存好的，没有就当场算并存下。读不出来返回 null。</summary>
        private static ulong[] GalSimHash(GalleryItem it, byte[] gray = null)
        {
            string key = GalKey(it);
            lock (_galSimLock) { GalSimLoadLocked(); ulong[] v; if (_galSimStore.TryGetValue(key, out v) && (v != null || gray == null)) return v; }
            if (gray == null) gray = GalGray32(it);
            ulong[] r = null;
            if (gray != null) { ulong p, d; HashFromGray(gray, out p, out d); r = new[] { p, d }; }
            lock (_galSimLock)
            {
                _galSimStore[key] = r;
                _galSimPending.Add(key + "\t" + (r == null ? "x" : r[0].ToString("x16") + "\t" + r[1].ToString("x16")));
                if (_galSimPending.Count >= 100) GalSimFlushLocked();
            }
            return r;
        }

        private static bool GalSimKnown(GalleryItem it) { lock (_galSimLock) { GalSimLoadLocked(); return _galSimStore.ContainsKey(GalKey(it)); } }

        /// <summary>相册列好以后在后台把还没算过的图算一遍（等参数读完再开始，新的先算）。</summary>
        private static void GalStartSimIndex()
        {
            int my = Interlocked.Increment(ref _galSimToken);
            var th = new Thread(() =>
            {
                try
                {
                    // 先让参数读完（它更要紧）
                    for (int k = 0; k < 600; k++) { lock (_galLock) { if (_galDone >= _galTotal) break; } Thread.Sleep(1000); if (my != _galSimToken) return; }
                    List<GalleryItem> todo;
                    lock (_galLock) todo = _gal.ToList();
                    todo = todo.Where(x => !GalSimKnown(x)).ToList();
                    if (todo.Count == 0) return;
                    _galSimRunning = true;
                    int n = 0;
                    foreach (var it in todo)
                    {
                        if (my != _galSimToken) break;
                        GalSimHash(it);
                        if (++n % 32 == 0) Thread.Sleep(5);
                    }
                    lock (_galSimLock) GalSimFlushLocked();
                    LogInfo("相似图指纹算完 " + n + " 张");
                }
                catch (Exception ex) { LogWarn("算相似图指纹：" + ex.Message); }
                finally { if (my == _galSimToken) _galSimRunning = false; }
            }) { IsBackground = true, Priority = System.Threading.ThreadPriority.Lowest, Name = "galsim" };
            th.Start();
        }

        /// <summary>找相似图：返回按相似度排好的图（目标图排第一）和每张的 pHash 距离；done / total = 已算好指纹的张数 / 总张数。</summary>
        private static List<KeyValuePair<GalleryItem, int>> GalFindSimilar(GalleryItem target, int threshold, bool rot, bool flip, out bool ok, out int done, out int total)
        {
            var res = new List<KeyValuePair<GalleryItem, int>>();
            ok = false; done = 0;
            List<GalleryItem> all;
            lock (_galLock) all = _gal.ToList();
            total = all.Count;
            byte[] g = GalGray32(target);
            if (g == null) return res;
            GalSimHash(target, g);
            var q = BuildSimQueryFromGray(g, threshold, rot, flip);
            ok = true;
            var hits = new List<Tuple<GalleryItem, int, int>>();
            lock (_galSimLock)
            {
                GalSimLoadLocked();
                foreach (var x in all)
                {
                    ulong[] v;
                    if (!_galSimStore.TryGetValue(GalKey(x), out v)) continue;
                    done++;
                    if (v == null) continue;
                    int dd, dp = q.Distance(v[0], v[1], out dd);
                    if (x.Id == target.Id) continue;
                    if (dp >= 0) hits.Add(Tuple.Create(x, dp, dd));
                }
                GalSimFlushLocked();
            }
            if (GalPhFilterOn) hits.RemoveAll(h => GalPhRuleOf(h.Item1) != null);   // 同电脑版：过滤总开关打开时，命中过滤规则的图也不出现
            res.Add(new KeyValuePair<GalleryItem, int>(target, 0));
            foreach (var h in hits.OrderBy(h => h.Item2).ThenBy(h => h.Item3).ThenByDescending(h => h.Item1.Time)) res.Add(new KeyValuePair<GalleryItem, int>(h.Item1, h.Item2));
            return res;
        }
    }
}
