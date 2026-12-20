using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace TiefseeFilterApp
{
    /// <summary>一张打开的图片：原文件、当前显示的文件（解混淆后是还原出的 PNG）、解析结果。</summary>
    internal sealed class InspectedImage
    {
        public int Id;
        public string Name = "";
        public string OriginalFile = "";
        public string ShownFile = "";
        public bool Untomato;          // 自动解除了小番茄混淆
        public bool Manual;            // 手动解混淆后的样子
        public InspectedImage Before;  // 手动解混淆前的样子（撤销用）
        public ImageRecord Rec;
        public Dictionary<string, object> Json;
    }

    // 安卓版的「拖图看元数据」：流程和电脑版 DropInspect.cs 一样（读元数据 → 读不出来就看是不是小番茄混淆 → 结构化提示词 + token 数 + 模型系列）
    internal static partial class Program
    {
        private static int _nextId;
        private static readonly Dictionary<int, InspectedImage> _images = new Dictionary<int, InspectedImage>();

        internal static InspectedImage GetImage(int id) { lock (_images) { InspectedImage v; return _images.TryGetValue(id, out v) ? v : null; } }

        internal static InspectedImage InspectFile(string file, string displayName)
        {
            Directory.CreateDirectory(DropDir);
            int id = Interlocked.Increment(ref _nextId);
            var img = new InspectedImage { Id = id, Name = string.IsNullOrEmpty(displayName) ? Path.GetFileName(file) : displayName, OriginalFile = file, ShownFile = file };
            MetaResult meta = ClassifyMetadata(file, true, false);
            string tomatoDetail = "";
            if (!meta.ReadFailed && meta.Source == "none")
            {
                string restored = TryUndoTomato(file, Path.Combine(DropDir, "img_" + id + "_restored.png"), out tomatoDetail);
                if (restored != null)
                {
                    MetaResult meta2 = ClassifyMetadata(restored, true, false);
                    if (!meta2.ReadFailed)
                    {
                        img.ShownFile = restored; meta = meta2; img.Untomato = true;
                        string stem = Path.GetFileNameWithoutExtension(img.Name);
                        img.Name = (string.IsNullOrEmpty(stem) ? "图片" : stem) + "_已还原.png";
                    }
                }
            }
            FillImage(img, meta);
            img.Json["tomato_detail"] = tomatoDetail ?? "";
            lock (_images) _images[id] = img;
            return img;
        }

        private static void FillImage(InspectedImage img, MetaResult meta)
        {
            var fi = new FileInfo(img.ShownFile);
            var rec = new ImageRecord
            {
                id = img.Id, path = img.ShownFile, name = img.Name, size = fi.Exists ? fi.Length : 0, mtime = fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0,
                source = string.IsNullOrEmpty(meta.Source) ? "none" : meta.Source, model = meta.Model ?? "", prompt = meta.Prompt ?? "", origin_tag = "drop"
            };
            img.Rec = rec;
            Dictionary<string, object> detail = null;
            if (rec.source != "none")
            {
                try
                {
                    detail = BuildPromptDetail(rec);
                    detail["raw"] = rec.prompt ?? "";
                    try { detail["tok"] = BuildTokenCounts(rec, detail); } catch (Exception ex) { LogWarn("token 数：" + ex.Message); }
                }
                catch (Exception ex) { LogWarn("解析提示词：" + ex.Message); detail = null; }
            }
            string family = "";
            try { family = rec.source != "none" ? ModelFamilyOf(rec) : ""; } catch { }
            int w = 0, h = 0;
            try { ReadImageSize(img.ShownFile, out w, out h); } catch { }
            img.Json = new Dictionary<string, object>
            {
                { "id", img.Id }, { "name", img.Name }, { "size", rec.size }, { "w", w }, { "h", h },
                { "source", rec.source }, { "model", rec.model }, { "family", family }, { "prompt", rec.prompt },
                { "detail", detail }, { "untomato", img.Untomato }, { "manual", img.Manual }, { "read_failed", meta.ReadFailed }
            };
        }

        /// <summary>手动解混淆（自动没认出来时）；已经是手动解混淆后的样子时撤销。返回新的图片（id 不变）。</summary>
        internal static InspectedImage ToggleManualUntomato(int id, out string message)
        {
            message = "";
            var cur = GetImage(id);
            if (cur == null) { message = "找不到这张图"; return null; }
            if (cur.Manual && cur.Before != null)
            {
                lock (_images) _images[id] = cur.Before;
                message = "已撤销解混淆";
                return cur.Before;
            }
            int w, h; bool alpha; string why;
            int[] px = LoadArgbPixels(cur.ShownFile, false, out w, out h, out alpha, out why);
            if (px == null) { message = "没法解混淆：" + why; return null; }
            int dir; double ratio; string detail;
            int[] restored = ForceTomatoPixels(px, w, h, out dir, out ratio, out detail);
            if (restored == null) { message = "没法解混淆：" + detail; return null; }
            string outFile = Path.Combine(DropDir, "img_" + id + "_manual" + dir + ".png");
            using (var fs = new FileStream(outFile, FileMode.Create, FileAccess.Write)) SaveArgbPng(restored, w, h, alpha, fs);
            var img = new InspectedImage { Id = id, Name = Path.GetFileNameWithoutExtension(cur.Name) + "_已还原.png", OriginalFile = cur.OriginalFile, ShownFile = outFile, Manual = true, Before = cur };
            MetaResult meta = ClassifyMetadata(outFile, true, false);
            FillImage(img, meta);
            img.Json["manual_ratio"] = ratio;
            lock (_images) _images[id] = img;
            message = ratio > 1.1 ? "已解混淆，但解出来不太像原图，可能这张本来就没有混淆，可以撤销" : "已解混淆";
            return img;
        }

        /// <summary>生成混淆图（小番茄算法）：返回 PNG 文件路径。已经是还原后的样子时，从还原后的画面重新混淆。</summary>
        internal static string MakeScrambled(int id, out string message)
        {
            message = "";
            var cur = GetImage(id);
            if (cur == null) { message = "找不到这张图"; return null; }
            int w, h; bool alpha; string why;
            int[] px = LoadArgbPixels(cur.ShownFile, true, out w, out h, out alpha, out why);
            if (px == null) { message = "没法生成混淆图：" + why; return null; }
            int[] curve = GilbertCurve(w, h);
            var dst = new int[px.Length];
            TomatoPermute(px, dst, curve, false);
            string stem = Path.GetFileNameWithoutExtension(cur.Name);
            if (stem.EndsWith("_已还原")) stem = stem.Substring(0, stem.Length - 4);
            string dir = Path.Combine(DropDir, "share");
            Directory.CreateDirectory(dir);
            string outFile = Path.Combine(dir, SafeFileName(stem) + "_混淆.png");
            using (var fs = new FileStream(outFile, FileMode.Create, FileAccess.Write)) SaveArgbPng(dst, w, h, alpha, fs);
            return outFile;
        }

        internal static string SafeFileName(string s)
        {
            if (string.IsNullOrEmpty(s)) s = "image";
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return s.Length > 80 ? s.Substring(0, 80) : s;
        }

        internal static string ToJson(object o) { return NewJson().Serialize(o); }
    }
}
