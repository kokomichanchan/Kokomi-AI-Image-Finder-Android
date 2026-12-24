using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace TiefseeFilterApp
{
    /// <summary>
    /// 丢了就找不回来的小文件（星标、配对过的电脑、「不是占位图」标记）的读写。
    /// 以前读失败时当成「没有内容」接着用，下一次保存就把原来的全盖掉了。现在：
    /// · 读：正式文件 → 上一份备份（.bak）；内容坏了的那份另存成 .bad，不直接丢；暂时读不了时返回 false，这时不许写。
    /// · 写：先写临时文件并落盘 → 原来那份是好的就留作 .bak → 换上新的。返回 false = 没存下来，调用的地方要告诉用户。
    /// </summary>
    internal static partial class Program
    {
        private static readonly Dictionary<string, long> _keepFailAt = new Dictionary<string, long>(StringComparer.Ordinal);

        /// <summary>true = d 是文件里的内容（还没有这个文件时是空的）；false = 现在读不了，不能当成空的，也不能写。</summary>
        private static bool KeepRead(string path, string what, out IDictionary d)
        {
            d = null;
            // 刚失败过：5 秒内不再试（有的地方每张图都会问一次）
            lock (_keepFailAt) { long at; if (_keepFailAt.TryGetValue(path, out at) && System.Environment.TickCount64 - at < 5000) return false; }
            foreach (string f in new[] { path, path + ".bak" })
            {
                if (!File.Exists(f)) continue;
                string txt = null;
                for (int i = 0; i < 3 && txt == null; i++)
                {
                    try { txt = File.ReadAllText(f, Encoding.UTF8); }
                    catch (Exception ex) { LogWarn("读" + what + "：" + ex.Message); Thread.Sleep(60); }
                }
                if (txt != null)
                {
                    d = KeepParse(txt);
                    if (d != null) { if (f != path) LogWarn(what + "：正式文件没有了或者坏了，用的是上一份备份"); return true; }
                    try { File.Copy(f, f + ".bad", true); LogWarn(what + "：" + Path.GetFileName(f) + " 的内容坏了，已另存成 .bad"); continue; }
                    catch (Exception ex) { LogWarn("另存坏掉的" + what + "：" + ex.Message); }
                }
                lock (_keepFailAt) _keepFailAt[path] = System.Environment.TickCount64;
                return false;
            }
            d = new Dictionary<string, object>();
            return true;
        }

        private static IDictionary KeepParse(string txt)
        {
            try { return string.IsNullOrWhiteSpace(txt) ? null : NewJson().DeserializeObject(txt) as IDictionary; } catch { return null; }
        }

        private static bool KeepWrite(string path, string what, object o)
        {
            try
            {
                Directory.CreateDirectory(FilesRoot);
                string tmp = path + ".tmp";
                var bytes = new UTF8Encoding(false).GetBytes(NewJson().Serialize(o));
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write)) { fs.Write(bytes, 0, bytes.Length); fs.Flush(true); }
                // 坏掉的不能盖掉好的备份
                if (File.Exists(path) && KeepParse(File.ReadAllText(path, Encoding.UTF8)) != null) { File.Copy(path, path + ".bak.tmp", true); File.Move(path + ".bak.tmp", path + ".bak", true); }
                File.Move(tmp, path, true);
                return true;
            }
            catch (Exception ex) { LogWarn("保存" + what + "：" + ex.Message); return false; }
        }
    }
}
