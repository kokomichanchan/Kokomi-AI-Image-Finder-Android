using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;

// 共用的电脑版源码开头 using 了这些 Windows 专属命名空间：安卓上给出空的同名命名空间，让 using 能通过（真正用到 Windows 类的地方已用 #if 隔开）
namespace System.Windows.Forms { internal static class KokomiAndroidPlaceholder { } }
namespace System.Drawing.Imaging { internal static class KokomiAndroidPlaceholder { } }

namespace System.Web.Script.Serialization
{
    /// <summary>
    /// 电脑版用的 .NET Framework JavaScriptSerializer 在安卓上没有：这里按它的行为写一个够用的替身。
    /// DeserializeObject：对象 → Dictionary&lt;string, object&gt;，数组 → object[]，整数 → int / long / decimal，小数 → decimal（太大时 double），true/false/null。
    /// Serialize：字符串、数字、布尔、null、字典（键转字符串）、列表 / 数组，其它对象按公开字段和属性输出。
    /// </summary>
    public class JavaScriptSerializer
    {
        public int MaxJsonLength { get; set; } = 2097152;
        public int RecursionLimit { get; set; } = 100;

        public object DeserializeObject(string input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            var p = new Parser(input, RecursionLimit);
            p.SkipWs();
            object v = p.ReadValue(0);
            p.SkipWs();
            if (!p.End) throw new ArgumentException("JSON 末尾有多余的内容");
            return v;
        }

        public string Serialize(object obj)
        {
            var sb = new StringBuilder();
            Write(sb, obj, 0);
            return sb.ToString();
        }

        private void Write(StringBuilder sb, object v, int depth)
        {
            if (depth > RecursionLimit) throw new InvalidOperationException("嵌套太深");
            if (v == null || v is DBNull) { sb.Append("null"); return; }
            switch (v)
            {
                case string s: WriteString(sb, s); return;
                case char c: WriteString(sb, c.ToString()); return;
                case bool b: sb.Append(b ? "true" : "false"); return;
                case int or long or short or byte or sbyte or uint or ulong or ushort:
                    sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture)); return;
                case double d: sb.Append(double.IsNaN(d) || double.IsInfinity(d) ? "null" : d.ToString("R", CultureInfo.InvariantCulture)); return;
                case float f: sb.Append(float.IsNaN(f) || float.IsInfinity(f) ? "null" : f.ToString("R", CultureInfo.InvariantCulture)); return;
                case decimal m: sb.Append(m.ToString(CultureInfo.InvariantCulture)); return;
                case DateTime dt: WriteString(sb, dt.ToString("o", CultureInfo.InvariantCulture)); return;
                case Enum e: sb.Append(Convert.ToInt64(e, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)); return;
            }
            if (v is IDictionary dict)
            {
                sb.Append('{'); bool first = true;
                foreach (DictionaryEntry kv in dict)
                {
                    if (!first) sb.Append(','); first = false;
                    WriteString(sb, Convert.ToString(kv.Key, CultureInfo.InvariantCulture));
                    sb.Append(':'); Write(sb, kv.Value, depth + 1);
                }
                sb.Append('}'); return;
            }
            if (v is IEnumerable list)
            {
                sb.Append('['); bool first = true;
                foreach (object o in list) { if (!first) sb.Append(','); first = false; Write(sb, o, depth + 1); }
                sb.Append(']'); return;
            }
            // 其它对象：公开字段和可读属性
            sb.Append('{'); bool f2 = true;
            var t = v.GetType();
            foreach (var fi in t.GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!f2) sb.Append(','); f2 = false;
                WriteString(sb, fi.Name); sb.Append(':'); Write(sb, fi.GetValue(v), depth + 1);
            }
            foreach (var pi in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!pi.CanRead || pi.GetIndexParameters().Length > 0) continue;
                if (!f2) sb.Append(','); f2 = false;
                WriteString(sb, pi.Name); sb.Append(':'); Write(sb, pi.GetValue(v, null), depth + 1);
            }
            sb.Append('}');
        }

        private static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '<': sb.Append("\\u003c"); break;   // 和 JavaScriptSerializer 一样转义，放进网页 / 脚本里更安全
                    case '>': sb.Append("\\u003e"); break;
                    case '&': sb.Append("\\u0026"); break;
                    case '\'': sb.Append("\\u0027"); break;
                    case (char)0x2028: sb.Append("\\u2028"); break;
                    case (char)0x2029: sb.Append("\\u2029"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        private sealed class Parser
        {
            private readonly string s; private int i; private readonly int limit;
            public Parser(string text, int recursionLimit) { s = text; limit = recursionLimit; }
            public bool End { get { return i >= s.Length; } }
            public void SkipWs() { while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\n' || s[i] == '\r' || s[i] == '﻿')) i++; }

            public object ReadValue(int depth)
            {
                if (depth > limit) throw new ArgumentException("JSON 嵌套太深");
                SkipWs();
                if (i >= s.Length) throw new ArgumentException("JSON 不完整");
                char c = s[i];
                if (c == '{') return ReadObject(depth);
                if (c == '[') return ReadArray(depth);
                if (c == '"' || c == '\'') return ReadString();
                if (c == 't' && Match("true")) return true;
                if (c == 'f' && Match("false")) return false;
                if (c == 'n' && Match("null")) return null;
                if (c == '-' || (c >= '0' && c <= '9')) return ReadNumber();
                throw new ArgumentException("JSON 里有看不懂的字符：" + c);
            }

            private bool Match(string word)
            {
                if (string.CompareOrdinal(s, i, word, 0, word.Length) != 0) return false;
                i += word.Length; return true;
            }

            private Dictionary<string, object> ReadObject(int depth)
            {
                var d = new Dictionary<string, object>();
                i++; SkipWs();
                if (i < s.Length && s[i] == '}') { i++; return d; }
                while (true)
                {
                    SkipWs();
                    if (i >= s.Length) throw new ArgumentException("JSON 对象没有结束");
                    string key = (s[i] == '"' || s[i] == '\'') ? ReadString() : ReadBareKey();
                    SkipWs();
                    if (i >= s.Length || s[i] != ':') throw new ArgumentException("JSON 对象缺少冒号");
                    i++;
                    d[key] = ReadValue(depth + 1);
                    SkipWs();
                    if (i >= s.Length) throw new ArgumentException("JSON 对象没有结束");
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == '}') { i++; return d; }
                    throw new ArgumentException("JSON 对象里缺少逗号");
                }
            }

            private string ReadBareKey()
            {
                int st = i;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_' || s[i] == '$')) i++;
                if (i == st) throw new ArgumentException("JSON 键名不对");
                return s.Substring(st, i - st);
            }

            private object[] ReadArray(int depth)
            {
                var list = new List<object>();
                i++; SkipWs();
                if (i < s.Length && s[i] == ']') { i++; return list.ToArray(); }
                while (true)
                {
                    list.Add(ReadValue(depth + 1));
                    SkipWs();
                    if (i >= s.Length) throw new ArgumentException("JSON 数组没有结束");
                    if (s[i] == ',') { i++; continue; }
                    if (s[i] == ']') { i++; return list.ToArray(); }
                    throw new ArgumentException("JSON 数组里缺少逗号");
                }
            }

            private string ReadString()
            {
                char q = s[i++];
                var sb = new StringBuilder();
                while (i < s.Length)
                {
                    char c = s[i++];
                    if (c == q) return sb.ToString();
                    if (c != '\\') { sb.Append(c); continue; }
                    if (i >= s.Length) break;
                    char e = s[i++];
                    switch (e)
                    {
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'u':
                            if (i + 4 > s.Length) throw new ArgumentException("JSON 转义不完整");
                            sb.Append((char)int.Parse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture)); i += 4; break;
                        default: sb.Append(e); break;
                    }
                }
                throw new ArgumentException("JSON 字符串没有结束");
            }

            private object ReadNumber()
            {
                int st = i;
                if (s[i] == '-') i++;
                while (i < s.Length && char.IsDigit(s[i])) i++;
                bool frac = false;
                if (i < s.Length && s[i] == '.') { frac = true; i++; while (i < s.Length && char.IsDigit(s[i])) i++; }
                if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
                {
                    frac = true; i++;
                    if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
                    while (i < s.Length && char.IsDigit(s[i])) i++;
                }
                string t = s.Substring(st, i - st);
                if (!frac)
                {
                    int iv; if (int.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out iv)) return iv;
                    long lv; if (long.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out lv)) return lv;
                }
                decimal dv; if (decimal.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out dv)) return dv;
                return double.Parse(t, NumberStyles.Float, CultureInfo.InvariantCulture);
            }
        }
    }
}

namespace TiefseeFilterApp
{
    internal static partial class Program
    {
        // 电脑版的日志 / JSON / 临时目录在安卓上的对应
        private static void LogInfo(string msg) { Android.Util.Log.Info("Kokomi", msg ?? ""); }
        private static void LogWarn(string msg) { Android.Util.Log.Warn("Kokomi", msg ?? ""); }
        private static void LogError(string context, Exception ex) { Android.Util.Log.Error("Kokomi", context + "：" + ex); }

        /// <summary>出错时给用户看的一句话：what（什么没成功）+ 看得懂的原因；认不出原因就只说「请再试一次」。原文记进日志。
        /// 系统和 .NET 的报错是英文，还带着手机内部的路径，不能直接显示。</summary>
        internal static string ErrText(string what, Exception ex)
        {
            LogWarn(what + "：" + ex);
            string why = ErrReason(ex);
            return why.Length > 0 ? what + "：" + why : what + "，请再试一次";
        }

        /// <summary>常见错误的中文原因；认不出来的返回空。自己抛出的、电脑发来的本来就是中文，原样保留。</summary>
        internal static string ErrReason(Exception ex)
        {
            while (ex is AggregateException && ex.InnerException != null) ex = ex.InnerException;
            string m = ex.Message ?? "";
            if (m.Length > 0 && m[0] >= 0x2E80) return m;   // 开头就是中文（只看开头：英文报错后面带的路径里也可能有中文）
            string all = ex.ToString();
            Func<string, bool> has = s => all.IndexOf(s, StringComparison.Ordinal) >= 0;   // 要分大小写：堆栈里的 FileAccess 也含有「eacces」
            if (has("ENOSPC") || has("No space left") || has("IO_DiskFull")) return "手机存储空间不够了";
            if (ex is OutOfMemoryException || ex is Java.Lang.OutOfMemoryError) return "图太大，手机内存不够";
            if (has("IO_SharingViolation")) return "文件正在被占用，等几秒再试";
            if (ex is UnauthorizedAccessException || ex is Java.Lang.SecurityException || has("EACCES") || has("Permission denied")) return "没有权限读写这个文件";
            if (ex is FileNotFoundException || ex is DirectoryNotFoundException || has("FileNotFoundException") || has("ENOENT") || has("No content provider")) return "找不到这个文件，可能已经删掉或移走了";
            if (ex is Android.Content.ActivityNotFoundException) return "手机上没有能打开它的 App";
            if (ex is System.OperationCanceledException || ex is TimeoutException || ex is Java.Net.SocketTimeoutException) return "等太久没有回应";
            if (ex is System.Net.Http.HttpRequestException || ex is System.Net.WebException || ex is Java.Net.SocketException || ex is Java.Net.UnknownHostException || ex is Javax.Net.Ssl.SSLException) return "网络连不上";
            return "";
        }

        private static System.Web.Script.Serialization.JavaScriptSerializer NewJson()
        {
            return new System.Web.Script.Serialization.JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        }

        /// <summary>App 的缓存目录（MainActivity 启动时设置）。</summary>
        internal static string CacheRoot = "";
        private static string DropDir { get { return Path.Combine(string.IsNullOrEmpty(CacheRoot) ? Path.GetTempPath() : CacheRoot, "work"); } }
        private static byte[] ReadAllBytesShared(string path) { return File.ReadAllBytes(path); }
    }
}
