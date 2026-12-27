using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace TiefseeFilterApp
{
    /// <summary>
    /// 手机相册的「过滤图」（占位元数据：有人删掉原参数后写进 👻👻👻、Cleaned、There's nothing here 这种内容）。
    /// 规则引擎和默认规则用电脑版同一份（src\PlaceholderRules.cs）；手机上暂时只用默认规则，不能编辑。
    /// 总开关和「这张不是占位图」存 files/gallery_ph.json；尺寸 / 种子 / 软件这些参数后台读，存 files/gallery_params.tsv（可删，删了重读）。
    /// 总开关默认开（2026-12-26 用户定，同电脑版；以前默认关，自己点过开关、存过设置的照旧）。打开时：命中的图只在来源「过滤图」里出现，其它来源、全部、星标、模型计数、找相似图里都不出现（同电脑版）。
    /// </summary>
    internal static partial class Program
    {
        private sealed class GalPhSettings { public bool filter = true; public List<string> exceptions = new List<string>(); }

        private static string GalPhPath { get { return Path.Combine(FilesRoot, "gallery_ph.json"); } }
        private static string GalPrmPath { get { return Path.Combine(FilesRoot, "gallery_params.tsv"); } }
        private static readonly object _galPhLock = new object();
        private static GalPhSettings _galPh;
        private static HashSet<string> _galPhExc;
        private static List<PhCompiledRule> _galPhRules;
        private static int _galPhVer = 1;
        private static Dictionary<string, PhParams> _galPrm;
        private static readonly List<string> _galPrmPending = new List<string>();
        private static int _galPrmToken, _galPrmDone, _galPrmTotal;
        private static volatile bool _galPrmRunning;

        private static bool _galPhOk;   // 设置文件读出来了；没读出来时先按默认的用、不许保存，过几秒再读

        private static void GalPhLoadLocked()
        {
            if (_galPh != null && _galPhOk) return;
            if (_galPhRules == null) _galPhRules = CompilePhRules(DefaultPhRules());
            System.Collections.IDictionary d;
            _galPhOk = KeepRead(GalPhPath, "过滤图设置", out d);
            if (!_galPhOk) { if (_galPh == null) { _galPh = new GalPhSettings(); _galPhExc = new HashSet<string>(StringComparer.Ordinal); } return; }
            bool late = _galPh != null;
            var s = new GalPhSettings();
            if (d.Contains("filter") && d["filter"] is bool) s.filter = (bool)d["filter"];
            if (d.Contains("exceptions") && d["exceptions"] is System.Collections.IEnumerable && !(d["exceptions"] is string))
                foreach (object o in (System.Collections.IEnumerable)d["exceptions"]) if (o is string) s.exceptions.Add((string)o);
            _galPh = s;
            _galPhExc = new HashSet<string>(s.exceptions, StringComparer.Ordinal);
            if (late) Interlocked.Increment(ref _galPhVer);   // 前面是按默认设置判断的：重新判断
        }

        // 存下来了才算改了；返回要告诉用户的话，null = 好了
        private static string GalPhSaveLocked(GalPhSettings s)
        {
            if (!_galPhOk) return "存过滤设置的文件现在读不出来，这次没有改动。关掉 App 再打开试试";
            if (!KeepWrite(GalPhPath, "过滤图设置", new Dictionary<string, object> { { "filter", s.filter }, { "exceptions", s.exceptions } })) return "没能存下来，看看手机存储空间是不是满了";
            _galPh = s;
            _galPhExc = new HashSet<string>(s.exceptions, StringComparer.Ordinal);
            return null;
        }

        private static bool GalPhFilterOn { get { lock (_galPhLock) { GalPhLoadLocked(); return _galPh.filter; } } }
        private static int GalPhVersion { get { return Volatile.Read(ref _galPhVer); } }

        private static PhParams GalPrmOf(GalleryItem x)
        {
            lock (_galPhLock) { GalPrmLoadLocked(); PhParams p; return _galPrm.TryGetValue(GalKey(x), out p) ? p : null; }
        }

        /// <summary>这张图命中的过滤规则名（没命中、标了「不是占位图」、无数据返回 null）。按版本缓存在记录上。</summary>
        private static string GalPhRuleOf(GalleryItem x)
        {
            if (x == null || x.Source == "none") return null;
            int v = GalPhVersion;
            if (x.PhVer == v) return x.PhRule;
            List<PhCompiledRule> rules; HashSet<string> exc;
            lock (_galPhLock) { GalPhLoadLocked(); rules = _galPhRules; exc = _galPhExc; }
            string hit = null;
            try { hit = rules.Count == 0 ? null : MatchPhRules(rules, BuildPhInput(x.Source, x.Model, x.Prompt, GalPrmOf(x))); } catch { }
            bool isExc = hit != null && exc.Contains(GalKey(x));
            x.PhExcRule = isExc ? hit : null;
            x.PhRule = isExc ? null : hit;
            x.PhVer = v;
            return x.PhRule;
        }

        /// <summary>总开关打开时这张图要不要从普通列表里藏起来。</summary>
        private static bool GalPhHidden(GalleryItem x) { return GalPhFilterOn && GalPhRuleOf(x) != null; }

        /// <summary>/api/ph_switch {on}：过滤总开关（看电脑的图时网页直接问电脑的同名接口）。</summary>
        private static Dictionary<string, object> GalPhSwitch(bool on)
        {
            lock (_galPhLock)
            {
                GalPhLoadLocked();
                string err = GalPhSaveLocked(new GalPhSettings { filter = on, exceptions = _galPh.exceptions });
                if (err != null) return new Dictionary<string, object> { { "error", err } };
            }
            Interlocked.Increment(ref _galPhVer);
            LogInfo("过滤图：总开关" + (on ? "开" : "关"));
            return new Dictionary<string, object> { { "ok", true }, { "filter_on", on } };
        }

        /// <summary>/api/ph_exception {id, add}：「这张不是占位图」/ 撤销。</summary>
        private static Dictionary<string, object> GalPhException(int id, bool add)
        {
            var it = GalGet(id);
            if (it == null) return new Dictionary<string, object> { { "error", "找不到这张图" } };
            string key = GalKey(it);
            lock (_galPhLock)
            {
                GalPhLoadLocked();
                var list = _galPh.exceptions.Where(k => k != key).ToList();
                if (add) list.Add(key);
                if (list.Count > 20000) list.RemoveRange(0, list.Count - 20000);
                string err = GalPhSaveLocked(new GalPhSettings { filter = _galPh.filter, exceptions = list });
                if (err != null) return new Dictionary<string, object> { { "error", err } };
            }
            Interlocked.Increment(ref _galPhVer);
            GalPhRuleOf(it);
            return new Dictionary<string, object> { { "ok", true }, { "ph", it.PhRule ?? "" }, { "ph_exc", it.PhExcRule ?? "" } };
        }

        // ---------- NAI 生成方式（图生图 / 放大增强 / 局部重绘 / 精准参考 / Vibe，识别见 PromptDetail.cs FillNaiGens） ----------
        /// <summary>代号；null = 后台还没读到，空 = 普通文生图 / 不是 NAI。</summary>
        private static string GalGenOf(GalleryItem x)
        {
            if (x == null || x.Source != "novelai") return "";
            var p = GalPrmOf(x); return p != null ? p.Gen : null;
        }

        // ---------- 后台读参数 ----------
        private static void GalPrmLoadLocked()
        {
            if (_galPrm != null) return;
            _galPrm = new Dictionary<string, PhParams>(StringComparer.Ordinal);
            try
            {
                if (!File.Exists(GalPrmPath)) return;
                foreach (string line in File.ReadAllLines(GalPrmPath))
                {
                    var f = line.Split('\t');
                    if (f.Length < 10 || f[0].Length == 0) continue;
                    var p = new PhParams { W = PrmInt(f[1]), H = PrmInt(f[2]), AW = PrmInt(f[3]), AH = PrmInt(f[4]), Steps = PrmDbl(f[5]), Cfg = PrmDbl(f[6]), Seed = f[7], Sampler = f[8], Software = f[9], Gen = PrmGenFrom(f), GenOld = PrmGenIsOld(f) };
                    _galPrm[f[0]] = p;
                }
            }
            catch (Exception ex) { LogWarn("读过滤图参数：" + ex.Message); }
        }
        private static int PrmInt(string s) { int n; return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n) ? n : -1; }
        private static double PrmDbl(string s) { double d; return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : double.NaN; }
        private static string PrmTxt(string s) { return (s ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' '); }
        private static string PrmNumTxt(double d) { return double.IsNaN(d) ? "" : d.ToString("R", CultureInfo.InvariantCulture); }

        private static void GalPrmFlushLocked()
        {
            if (_galPrmPending.Count == 0) return;
            try { Directory.CreateDirectory(FilesRoot); File.AppendAllText(GalPrmPath, string.Join("\n", _galPrmPending) + "\n"); }
            catch (Exception ex) { LogWarn("存过滤图参数：" + ex.Message); }
            _galPrmPending.Clear();
        }

        /// <summary>相册列好、参数读完以后，把带元数据的图的尺寸 / 步数 / 种子 / 软件这些读出来（规则要用）。</summary>
        private static void GalStartPrmIndex()
        {
            int my = Interlocked.Increment(ref _galPrmToken);
            var th = new Thread(() =>
            {
                try
                {
                    for (int k = 0; k < 600; k++) { lock (_galLock) { if (_galDone >= _galTotal) break; } Thread.Sleep(1000); if (my != _galPrmToken) return; }
                    List<GalleryItem> ai;
                    lock (_galLock) ai = _gal.Where(x => x.Source != "none").ToList();
                    List<GalleryItem> todo;
                    lock (_galPhLock) { GalPrmLoadLocked(); todo = ai.Where(x => { PhParams p0; return !_galPrm.TryGetValue(GalKey(x), out p0) || ((p0.Gen == null || p0.GenOld) && x.Source == "novelai"); }).ToList(); } // 以前读的没有 NAI 生成方式这一栏：再读一次
                    _galPrmTotal = ai.Count; _galPrmDone = ai.Count - todo.Count;
                    if (todo.Count == 0) return;
                    _galPrmRunning = true;
                    long last = System.Environment.TickCount64;
                    foreach (var it in todo)
                    {
                        if (my != _galPrmToken) break;
                        PhParams p;
                        try
                        {
                            var det = GalReadDetail(it);
                            p = PhParamsFromDet(det, it.W > 0 ? it.W : -1, it.H > 0 ? it.H : -1);
                        }
                        catch { continue; }
                        lock (_galPhLock)
                        {
                            string key = GalKey(it);
                            _galPrm[key] = p;
                            _galPrmPending.Add(key + "\t" + p.W + "\t" + p.H + "\t" + p.AW + "\t" + p.AH + "\t" + PrmNumTxt(p.Steps) + "\t" + PrmNumTxt(p.Cfg) + "\t" + PrmTxt(p.Seed) + "\t" + PrmTxt(p.Sampler) + "\t" + PrmTxt(p.Software) + "\t" + PrmGenText(p.Gen));
                            if (_galPrmPending.Count >= 50) GalPrmFlushLocked();
                        }
                        _galPrmDone++;
                        if (System.Environment.TickCount64 - last > 2000) { last = System.Environment.TickCount64; Interlocked.Increment(ref _galPhVer); }
                    }
                    lock (_galPhLock) GalPrmFlushLocked();
                    Interlocked.Increment(ref _galPhVer);
                    LogInfo("过滤图参数读完 " + todo.Count + " 张");
                }
                catch (Exception ex) { LogWarn("读过滤图参数：" + ex.Message); }
                finally { if (my == _galPrmToken) _galPrmRunning = false; }
            }) { IsBackground = true, Priority = System.Threading.ThreadPriority.Lowest, Name = "galprm" };
            th.Start();
        }
    }
}
