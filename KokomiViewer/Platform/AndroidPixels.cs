using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Android.Graphics;
using Android.Media;
using Android.Runtime;
using Stream = System.IO.Stream;

namespace TiefseeFilterApp
{
    // 读像素 / 存 PNG 的安卓实现（电脑版用 GDI+，见 src\StealthPng.cs、src\TomatoScramble.cs 里 #if !KOKOMI_ANDROID 的部分）。
    // 要点：按「不预乘透明度」解码、按原样拷出像素（copyPixelsToBuffer），不做颜色空间转换——NAI 隐写藏在像素最低位，差 1 就读不出来。
    internal static partial class Program
    {
        private static BitmapFactory.Options RawDecodeOptions()
        {
            return new BitmapFactory.Options { InPremultiplied = false, InPreferredConfig = Bitmap.Config.Argb8888, InScaled = false };
        }

        /// <summary>把位图的像素按原样拷成 R G B A 字节。</summary>
        private static byte[] CopyRgba(Bitmap bmp)
        {
            int n = bmp.RowBytes * bmp.Height;
            using (var bb = Java.Nio.ByteBuffer.AllocateDirect(n))
            {
                bmp.CopyPixelsToBuffer(bb);
                var arr = new byte[n];
                IntPtr p = JNIEnv.GetDirectBufferAddress(bb.Handle);
                Marshal.Copy(p, arr, 0, n);
                return arr;
            }
        }

        private static bool LoadStealthBgra(string filePath, bool fastAlphaOnly, out byte[] buf, out int w, out int h, out int stride, out bool hasAlpha)
        {
            buf = null; w = h = stride = 0; hasAlpha = false;
            var bo = new BitmapFactory.Options { InJustDecodeBounds = true };
            BitmapFactory.DecodeFile(filePath, bo);
            w = bo.OutWidth; h = bo.OutHeight;
            if (w <= 0 || h <= 0 || (long)w * h > 4096L * 4096 || (long)w * h < 64) return false;
            using (var bmp = BitmapFactory.DecodeFile(filePath, RawDecodeOptions()))
            {
                if (bmp == null) return false;
                w = bmp.Width; h = bmp.Height;
                hasAlpha = bmp.HasAlpha;
                if (fastAlphaOnly && !hasAlpha) return false;
                byte[] rgba = CopyRgba(bmp);
                int rb = bmp.RowBytes;
                // 换成电脑版 LockBits 的内存顺序 B G R A
                stride = w * 4;
                buf = new byte[stride * h];
                for (int y = 0; y < h; y++)
                {
                    int si = y * rb, di = y * stride;
                    for (int x = 0; x < w; x++, si += 4, di += 4)
                    {
                        buf[di] = rgba[si + 2]; buf[di + 1] = rgba[si + 1]; buf[di + 2] = rgba[si]; buf[di + 3] = rgba[si + 3];
                    }
                }
            }
            return true;
        }

        // ---------- HEIC 给网页看 ----------
        // 手机相机的「高效」格式（HEIC / HEIF）网页组件不会解，给网页看之前先转成 JPEG。只管显示：分享、保存、读参数用的都是原文件。
        private static readonly System.Threading.SemaphoreSlim _heicGate = new System.Threading.SemaphoreSlim(2);   // 一张解开要几十到一百多 MB，最多两张一起转

        /// <summary>转成 JPEG；转不了（安卓 9 以前、文件坏了）返回 null。</summary>
        internal static Stream HeicToJpeg(Func<ImageDecoder.Source> open)
        {
            if (Android.OS.Build.VERSION.SdkInt < Android.OS.BuildVersionCodes.P) return null;
            _heicGate.Wait();
            try
            {
                using (var src = open())
                using (var bmp = ImageDecoder.DecodeBitmap(src, new HeicSize()))
                {
                    if (bmp == null) return null;
                    try
                    {
                        var ms = new MemoryStream();
                        if (!bmp.Compress(Bitmap.CompressFormat.Jpeg, 92, ms)) return null;
                        ms.Position = 0;
                        return ms;
                    }
                    finally { bmp.Recycle(); }
                }
            }
            catch (Exception ex) { LogWarn("HEIC 转成 JPEG：" + ex.Message); return null; }
            finally { _heicGate.Release(); }
        }

        /// <summary>最长边超过 6000 的缩小几分之一再解，省内存（手机屏幕上看不出差别）。</summary>
        private sealed class HeicSize : Java.Lang.Object, ImageDecoder.IOnHeaderDecodedListener
        {
            public void OnHeaderDecoded(ImageDecoder decoder, ImageDecoder.ImageInfo info, ImageDecoder.Source source)
            {
                decoder.Allocator = ImageDecoderAllocator.Software;
                int m = Math.Max(info.Size.Width, info.Size.Height), k = 1;
                while (m / k > 6000) k++;
                if (k > 1) decoder.SetTargetSampleSize(k);
            }
        }

        /// <summary>打开网页之前先走一遍（MainActivity 的 WarmUp），用一张 1×1 的 PNG 代替 HEIC，走的是同一条路。</summary>
        internal static void HeicWarmUp()
        {
            byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
            HeicToJpeg(() => ImageDecoder.CreateSource(Java.Nio.ByteBuffer.Wrap(png)))?.Dispose();
        }

        private static int ExifOrientation(byte[] bytes)
        {
            try
            {
                using (var ms = new MemoryStream(bytes, false))
                {
                    var ex = new ExifInterface(ms);
                    return ex.GetAttributeInt(ExifInterface.TagOrientation, 1);
                }
            }
            catch { return 1; }
        }

        private static int[] LoadArgbPixels(byte[] bytes, bool applyExif, out int w, out int h, out bool hasAlpha, out string why)
        {
            w = h = 0; hasAlpha = false; why = "";
            try
            {
                var bo = new BitmapFactory.Options { InJustDecodeBounds = true };
                BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, bo);
                if (bo.OutWidth <= 0) { why = "读不出这张图"; return null; }
                if (bo.OutMimeType == "image/gif") { why = "GIF 动图不支持"; return null; }
                if ((long)bo.OutWidth * bo.OutHeight > TomatoMaxPixels) { why = "图片太大（" + bo.OutWidth + "×" + bo.OutHeight + "，最大 4096×4096）"; return null; }
                if (bo.OutWidth < 16 || bo.OutHeight < 16) { why = "图片太小（" + bo.OutWidth + "×" + bo.OutHeight + "）"; return null; }
                using (var bmp = BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, RawDecodeOptions()))
                {
                    if (bmp == null) { why = "读不出这张图"; return null; }
                    w = bmp.Width; h = bmp.Height; hasAlpha = bmp.HasAlpha;
                    byte[] rgba = CopyRgba(bmp);
                    int rb = bmp.RowBytes;
                    var px = new int[w * h];
                    for (int y = 0; y < h; y++)
                    {
                        int si = y * rb, di = y * w;
                        for (int x = 0; x < w; x++, si += 4) px[di + x] = (rgba[si + 3] << 24) | (rgba[si] << 16) | (rgba[si + 1] << 8) | rgba[si + 2];
                    }
                    if (applyExif)
                    {
                        int o = ExifOrientation(bytes);
                        if (o >= 2 && o <= 8) px = ApplyOrientation(px, ref w, ref h, o);
                    }
                    return px;
                }
            }
            catch (Exception ex) { why = ErrText("读不出像素", ex); return null; }
        }

        /// <summary>按 EXIF 方向（2~8）把像素转正，逐像素搬运，不重采样。</summary>
        private static int[] ApplyOrientation(int[] px, ref int w, ref int h, int o)
        {
            int W = w, H = h;
            bool swap = o >= 5;
            int nw = swap ? H : W, nh = swap ? W : H;
            var dst = new int[px.Length];
            for (int y = 0; y < H; y++)
                for (int x = 0; x < W; x++)
                {
                    int nx, ny;
                    switch (o)
                    {
                        case 2: nx = W - 1 - x; ny = y; break;              // 左右翻转
                        case 3: nx = W - 1 - x; ny = H - 1 - y; break;      // 转 180°
                        case 4: nx = x; ny = H - 1 - y; break;              // 上下翻转
                        case 5: nx = y; ny = x; break;                      // 沿主对角线翻转
                        case 6: nx = H - 1 - y; ny = x; break;              // 顺时针 90°
                        case 7: nx = H - 1 - y; ny = W - 1 - x; break;      // 沿副对角线翻转
                        default: nx = y; ny = W - 1 - x; break;             // 8：逆时针 90°
                    }
                    dst[ny * nw + nx] = px[y * W + x];
                }
            w = nw; h = nh;
            return dst;
        }

        private static void SaveArgbPng(int[] px, int w, int h, bool hasAlpha, string outFile)
        {
            using (var fs = new FileStream(outFile, FileMode.Create, FileAccess.Write, FileShare.Read)) SaveArgbPng(px, w, h, hasAlpha, fs);
        }

        /// <summary>把像素原样存成 PNG（自己编码：不经过系统图像库，保证每个像素一字不差；有透明通道时存 RGBA，否则 RGB）。</summary>
        private static void SaveArgbPng(int[] px, int w, int h, bool hasAlpha, Stream outStream)
        {
            int bpp = hasAlpha ? 4 : 3;
            byte[] raw;
            using (var ms = new MemoryStream())
            {
                using (var z = new ZLibStream(ms, CompressionLevel.Fastest, true))
                {
                    var row = new byte[1 + w * bpp];
                    for (int y = 0; y < h; y++)
                    {
                        row[0] = 0; // 不做行过滤
                        int o = 1, b = y * w;
                        for (int x = 0; x < w; x++)
                        {
                            int c = px[b + x];
                            row[o++] = (byte)(c >> 16); row[o++] = (byte)(c >> 8); row[o++] = (byte)c;
                            if (hasAlpha) row[o++] = (byte)(c >> 24);
                        }
                        z.Write(row, 0, row.Length);
                    }
                }
                raw = ms.ToArray();
            }
            outStream.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);
            var ihdr = new byte[13];
            PutBE(ihdr, 0, w); PutBE(ihdr, 4, h);
            ihdr[8] = 8; ihdr[9] = (byte)(hasAlpha ? 6 : 2); ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
            WriteChunk(outStream, "IHDR", ihdr);
            WriteChunk(outStream, "IDAT", raw);
            WriteChunk(outStream, "IEND", new byte[0]);
        }

        private static void PutBE(byte[] b, int at, int v) { b[at] = (byte)(v >> 24); b[at + 1] = (byte)(v >> 16); b[at + 2] = (byte)(v >> 8); b[at + 3] = (byte)v; }

        private static uint[] _crcTable;
        private static void WriteChunk(Stream s, string type, byte[] data)
        {
            if (_crcTable == null)
            {
                var t = new uint[256];
                for (uint n = 0; n < 256; n++) { uint c = n; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; t[n] = c; }
                _crcTable = t;
            }
            var len = new byte[4]; PutBE(len, 0, data.Length); s.Write(len, 0, 4);
            var tb = System.Text.Encoding.ASCII.GetBytes(type); s.Write(tb, 0, 4);
            s.Write(data, 0, data.Length);
            uint crc = 0xFFFFFFFFu;
            foreach (byte x in tb) crc = _crcTable[(crc ^ x) & 0xFF] ^ (crc >> 8);
            foreach (byte x in data) crc = _crcTable[(crc ^ x) & 0xFF] ^ (crc >> 8);
            crc ^= 0xFFFFFFFFu;
            var cb = new byte[4]; PutBE(cb, 0, (int)crc); s.Write(cb, 0, 4);
        }

        /// <summary>分辨率（只读文件头；EXIF 方向转了 90° 时宽高对调，和看到的一致）。</summary>
        internal static void ReadImageSize(string file, out int w, out int h)
        {
            var bo = new BitmapFactory.Options { InJustDecodeBounds = true };
            BitmapFactory.DecodeFile(file, bo);
            w = Math.Max(0, bo.OutWidth); h = Math.Max(0, bo.OutHeight);
            try
            {
                var ex = new ExifInterface(file);
                int o = ex.GetAttributeInt(ExifInterface.TagOrientation, 1);
                if (o >= 5 && o <= 8) { int t = w; w = h; h = t; }
            }
            catch { }
        }
    }
}
