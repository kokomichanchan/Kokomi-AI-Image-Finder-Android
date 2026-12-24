using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Database;
using Android.Graphics;
using Android.OS;
using Android.Provider;
using Android.Views;
using Android.Webkit;
using Android.Widget;
using Java.Interop;
using TiefseeFilterApp;

namespace KokomiViewer
{
    /// <summary>
    /// 唯一的界面：全屏 WebView 显示 Assets/www/index.html（风格和电脑版网页一致），
    /// 网页通过 KokomiNative 调用这里（选图、复制、保存、分享、解混淆、生成混淆图），图片和页面都从 https://app.kokomi.local/ 这个本地地址拦截返回。
    /// 也可以在相册 / QQ / 文件管理里「分享」图片到本 App。
    /// </summary>
    [Activity(MainLauncher = true,   // 名字用 AndroidManifest 里 application 的（测试版叫「扣扣米 测试版」）
        Exported = true, LaunchMode = LaunchMode.SingleTop,
        Theme = "@android:style/Theme.Material.NoActionBar",
        ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden | ConfigChanges.UiMode)]
    [IntentFilter(new[] { Intent.ActionSend }, Categories = new[] { Intent.CategoryDefault }, DataMimeType = "image/*")]
    [IntentFilter(new[] { Intent.ActionSendMultiple }, Categories = new[] { Intent.CategoryDefault }, DataMimeType = "image/*")]
    public class MainActivity : Activity
    {
        internal const string Host = "app.kokomi.local";
        private const int ReqPick = 1;
        private WebView _web;
        private bool _pageReady;
        private readonly List<string> _pendingJs = new List<string>();
        // 整个程序共用、不随界面重开归零：以前界面重开后又从 1 开始编，再把缓存清掉，先分享进来的图就变成了后面那张
        private static int _inputSeq;
        private static bool _cacheCleaned;
        private const int ReqPhotos = 2;
        private const int ReqTrash = 3;
        private List<int> _trashIds;   // 正在等系统确认删除的图
        private string _pageWanted = "";   // App 叫网页打开、还没开始的那一页
        private string _page = "";   // 现在显示的页面：gallery.html（相册图库）/ index.html（选图看参数）

        protected override void OnCreate(Bundle savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            // 不少地方是同步等网络 / 文件（缩略图、转发给电脑的请求），线程池默认只有几条线程，同时一多就要排队很久
            System.Threading.ThreadPool.GetMinThreads(out int wMin, out int ioMin);
            if (wMin < 32) System.Threading.ThreadPool.SetMinThreads(32, Math.Max(ioMin, 32));
            Program.CacheRoot = CacheDir.AbsolutePath;
            Program.FilesRoot = FilesDir.AbsolutePath;
            Program.GalContext = ApplicationContext;
            // 相册列好 / 有变化时马上告诉网页（不然网页要等下一次定时查状态，打开 App 白等一两秒）
            Program.GalNotify = () => RunJs("window.kk && kk.changed && kk.changed()");
            // 关于 / 检查更新（AppUpdate.cs）
            string tv = Intent?.GetStringExtra("kk_test_version");
            if (!string.IsNullOrEmpty(tv) && System.Text.RegularExpressions.Regex.IsMatch(tv, @"^\d+(\.\d+){1,2}$")) Program.AppVersionOverride = tv;   // 测试：当作是旧版本
            Program.AppCanInstall = () => Build.VERSION.SdkInt < BuildVersionCodes.O || PackageManager.CanRequestPackageInstalls();
            Program.AppOpenInstallPerm = () => RunOnUiThread(() =>
            {
                try { StartActivity(new Intent(Settings.ActionManageUnknownAppSources, Android.Net.Uri.Parse("package:" + PackageName))); }
                catch { try { StartActivity(new Intent(Settings.ActionSecuritySettings)); } catch { } }
            });
            Program.AppLaunchInstall = LaunchApkInstall;
            Program.AppUpdateNotify = () => RunJs("window.kk && kk.updateChanged && kk.updateChanged()");
            CleanCache();
            try
            {
                Window.SetStatusBarColor(Color.ParseColor("#0e0f21"));
                Window.SetNavigationBarColor(Color.ParseColor("#13152c"));
            }
            catch { }
#if DEBUG || KOKOMI_WEBDEBUG
            WebView.SetWebContentsDebuggingEnabled(true); // 调试版：电脑上可以用 Chrome 检查网页（测试用）
#endif
            _web = new WebView(this);
            _web.SetBackgroundColor(Color.ParseColor("#13152c"));
            var st = _web.Settings;
            st.JavaScriptEnabled = true;
            st.DomStorageEnabled = true;
            st.AllowFileAccess = false;
            st.AllowContentAccess = false;
            st.TextZoom = 100;
            var client = new LocalClient(this);
            _web.SetWebViewClient(client);
            _web.SetWebChromeClient(new WebChromeClient());
            _web.AddJavascriptInterface(new Bridge(this), "KokomiNative");
            // 安卓 15 起 App 一律画满整个屏幕（状态栏、底部导航条下面也画），网页顶栏会和状态栏叠在一起。
            // 这里在网页上下各垫一条和系统栏一样高的色条（上面和网页顶栏同色，下面和网页背景同色），键盘弹出时底下那条跟着变高。
            var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
            root.SetBackgroundColor(Color.ParseColor("#13152c"));
            var topBar = new View(this);
            topBar.SetBackgroundColor(Color.ParseColor("#0e0f21"));
            var bottomBar = new View(this);
            root.AddView(topBar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0));
            root.AddView(_web, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));
            root.AddView(bottomBar, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0));
            if (Build.VERSION.SdkInt >= BuildVersionCodes.R)
                root.SetOnApplyWindowInsetsListener(new SystemBarInsets(topBar, bottomBar));
            SetContentView(root);
            // 安卓 13 起返回键 / 返回手势走这个回调（目标版本 36 起不再调用 OnBackPressed）
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu)
                OnBackInvokedDispatcher.RegisterOnBackInvokedCallback(0, new BackInvoked(this));
            client.WarmUp();
            // 平时打开 = 相册图库；从别的 App 分享图片进来 = 选图看参数
            LoadPage(IsShareIntent(Intent) ? "index.html" : "gallery.html");
            HandleIntent(Intent);
        }

        internal void LoadPage(string page)
        {
            RunOnUiThread(() =>
            {
                if (_page == page) return;
                _page = page; _pageReady = false; _pendingJs.Clear();   // 上一页还没送出去的回答不要送给新的一页
                _pageWanted = page;
                _web.LoadUrl("https://" + Host + "/" + page);
            });
        }

        /// <summary>网页真的开始打开某一页了。不是 App 叫它打开的（网页自己在历史里退到了另一页）：把 _page 改成实际的，不然再按返回会以为已经在那一页、什么都不做。</summary>
        internal void PageStarted(string page)
        {
            if (_pageWanted.Length > 0) { if (page == _pageWanted) _pageWanted = ""; return; }
            if (page == _page) return;
            _page = page; _pageReady = false; _pendingJs.Clear();
        }

        private static bool IsShareIntent(Intent i) { return i != null && (i.Action == Intent.ActionSend || i.Action == Intent.ActionSendMultiple); }

        protected override void OnResume()
        {
            base.OnResume();
            Program.AppUpdateOnResume();      // 刚去设置里允许了「安装未知应用」：接着安装
            Program.AppUpdateAutoCheck(4000); // 每天自动检查一次更新
            // 回到 App：相册里可能多了新图（比如刚在 QQ 里保存的），重新列一遍（15 秒内不重复）
            if (_page == "gallery.html" && Program.CurrentPc() == null) { string perm = PhotoPerm(); if (perm != "denied") Program.GalleryRefresh(perm, false); }
        }

        // ---------- 读相册的权限 ----------
        /// <summary>full = 能看全部照片；partial = 只允许了部分照片（安卓 14+）；denied = 还没允许。</summary>
        internal string PhotoPerm()
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu)
            {
                if (CheckSelfPermission(Android.Manifest.Permission.ReadMediaImages) == Permission.Granted) return "full";
                if (Build.VERSION.SdkInt >= BuildVersionCodes.UpsideDownCake && CheckSelfPermission(Android.Manifest.Permission.ReadMediaVisualUserSelected) == Permission.Granted) return "partial";
                return "denied";
            }
            return CheckSelfPermission(Android.Manifest.Permission.ReadExternalStorage) == Permission.Granted ? "full" : "denied";
        }

        internal void RequestPhotos()
        {
            string[] perms = Build.VERSION.SdkInt >= BuildVersionCodes.UpsideDownCake ? new[] { Android.Manifest.Permission.ReadMediaImages, Android.Manifest.Permission.ReadMediaVisualUserSelected }
                : Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu ? new[] { Android.Manifest.Permission.ReadMediaImages }
                : new[] { Android.Manifest.Permission.ReadExternalStorage };
            RunOnUiThread(() => RequestPermissions(perms, ReqPhotos));
        }

        public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
        {
            base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
            if (requestCode != ReqPhotos) return;
            Program.GalleryRefresh(PhotoPerm(), true);
            RunJs("window.kk && kk.changed && kk.changed()");
        }

        internal void OpenAppSettings()
        {
            RunOnUiThread(() =>
            {
                try { StartActivity(new Intent(Android.Provider.Settings.ActionApplicationDetailsSettings, Android.Net.Uri.Parse("package:" + PackageName))); } catch { }
            });
        }

        /// <summary>图库里的一张图（手机相册的，或者电脑上的）拷到缓存，返回文件路径。</summary>
        private string GalleryFile(int id, out string name)
        {
            var pc = Program.CurrentPc();
            return pc != null ? Program.PcDownloadImage(pc, id, CacheDir.AbsolutePath, out name) : Program.GalleryFileForShare(id, CacheDir.AbsolutePath, out name);
        }

        private static int _workSeq;
        /// <summary>给这一次操作新建的工作文件夹（路径，还没建）：连着点几次、几张图同时处理时各用各的，不会写同一个文件。</summary>
        private string NewWorkDir() { return System.IO.Path.Combine(CacheDir.AbsolutePath, "work", "made", System.Threading.Interlocked.Increment(ref _workSeq).ToString()); }

        /// <summary>这次操作用完的临时文件删掉（要分享的已经拷进 work/share 了）。删不掉也没关系，下次打开 App 会整个清掉。</summary>
        private static void DropWork(string workDir, IEnumerable<string> files)
        {
            foreach (string f in files) { try { if (f != null) File.Delete(f); } catch { } }
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, true); } catch { }
        }

        private static readonly object _shareLock = new object();
        /// <summary>把要分享的图放进 work/share。排队写：同一张图连着点几次时写的是同一个文件。先删再写：别的 App 正在读的那份能接着读完。</summary>
        private static void CopyToShare(string file, string target)
        {
            if (string.Equals(System.IO.Path.GetFullPath(file), System.IO.Path.GetFullPath(target), StringComparison.Ordinal)) return;
            lock (_shareLock) { File.Delete(target); File.Copy(file, target, true); }
        }

        /// <summary>
        /// 图库里看图时的操作：share 分享（混淆图分享还原后的）/ share_clean 去掉参数再分享 / share_tomato 生成混淆图并分享 /
        /// save_tomato 生成混淆图存到相册 / save 存到手机（看电脑的图时）/ inspect 拿去「选图看参数」页。
        /// </summary>
        internal void GalleryAction(int id, string what)
        {
            Task.Run(() =>
            {
                string f = null, workDir = NewWorkDir();
                try
                {
                    if (what != "share") RunJs("kk.toast(" + Program.ToJson(what == "save" ? "正在保存…" : what == "inspect" ? "正在打开…" : what == "share_clean" || what == "save_clean" ? "正在去掉参数…" : what == "takoma" ? "正在打开 Takoma…" : "正在生成混淆图…") + ")");
                    string name;
                    f = GalleryFile(id, out name);
                    if (f == null) { RunJs("kk.toast('取不到这张图', 'err')"); return; }
                    if (what == "share") ShareFile(f, name);
                    else if (what == "takoma") ImportToTakoma(f, name);
                    else if (what == "share_clean" || what == "save_clean")
                    {
                        string outName, err;
                        string c = Program.StripMetadata(f, workDir, name, out outName, out err);
                        if (c == null) { RunJs("kk.toast(" + Program.ToJson(err) + ", 'err')"); return; }
                        if (what == "share_clean") ShareFile(c, outName);
                        else RunJs("kk.toast(" + Program.ToJson(SaveToGallery(c, outName).Replace("已保存", "去掉参数的图已保存")) + ", 'ok')");
                    }
                    else if (what == "share_tomato" || what == "save_tomato")
                    {
                        string err;
                        string c = Program.MakeScrambledFile(f, name, workDir, out err);
                        if (c == null) { RunJs("kk.toast(" + Program.ToJson(err) + ", 'err')"); return; }
                        bool still = Program.IsAnimWebp(f);
                        if (what == "share_tomato") { if (still) RunJs("kk.toast('动图只取第一帧做成了混淆图', 'ok')"); ShareFile(c, System.IO.Path.GetFileName(c)); }
                        else RunJs("kk.toast(" + Program.ToJson(SaveToGallery(c, System.IO.Path.GetFileName(c)).Replace("已保存", "混淆图已保存") + (still ? "（动图只取第一帧）" : "")) + ", 'ok')");
                    }
                    else if (what == "save") RunJs("kk.toast(" + Program.ToJson(SaveToGallery(f, name)) + ", 'ok')");
                    else
                    {
                        string ext = ExtForMime(SniffMime(f));
                        string inDir = System.IO.Path.Combine(CacheDir.AbsolutePath, "in");
                        Directory.CreateDirectory(inDir);
                        string file = System.IO.Path.Combine(inDir, "g_" + System.Threading.Interlocked.Increment(ref _inputSeq) + ext);
                        File.Copy(f, file, true);
                        var img = Program.InspectFile(file, name);
                        LoadPage("index.html");
                        RunJs("kk.addImage(" + Program.ToJson(img.Json) + ")");
                    }
                }
                catch (Exception ex) { RunJs("kk.toast(" + Program.ToJson(Program.ErrText("操作失败", ex)) + ", 'err')"); }
                finally { DropWork(workDir, new[] { f }); }
            });
        }

        protected override void OnNewIntent(Intent intent)
        {
            base.OnNewIntent(intent);
            HandleIntent(intent);
        }

        public override void OnBackPressed() { HandleBack(); }

        /// <summary>返回：先让网页关掉看图 / 全屏 / 弹出层；网页没有可关的，从「选图看参数」回到相册图库；已经在图库首页就退出。</summary>
        internal void HandleBack()
        {
            if (_pageReady) _web.EvaluateJavascript("window.kk && kk.back ? kk.back() : false", new BackCallback(this));
            else AfterPageBack();
        }

        private void AfterPageBack()
        {
            if (_page != "gallery.html") LoadPage("gallery.html");
            else FinishAfterTransition();
        }

        private sealed class BackCallback : Java.Lang.Object, IValueCallback
        {
            private readonly MainActivity _a;
            public BackCallback(MainActivity a) { _a = a; }
            public void OnReceiveValue(Java.Lang.Object value) { if ((value?.ToString() ?? "") != "true") _a.AfterPageBack(); }
        }

        private sealed class BackInvoked : Java.Lang.Object, Android.Window.IOnBackInvokedCallback
        {
            private readonly MainActivity _a;
            public BackInvoked(MainActivity a) { _a = a; }
            public void OnBackInvoked() { _a.HandleBack(); }
        }

        /// <summary>只清理本 App 自己缓存目录里的工作文件（上次打开的图片副本、解混淆结果）。</summary>
        private void CleanCache()
        {
            if (_cacheCleaned) return;   // 程序刚启动时清一次；界面重开时不清（前面分享进来的图、正在交给 QQ 的图还要用）
            _cacheCleaned = true;
            foreach (string sub in new[] { "in", "work" })
            {
                try
                {
                    string d = System.IO.Path.Combine(CacheDir.AbsolutePath, sub);
                    if (Directory.Exists(d)) Directory.Delete(d, true);
                }
                catch { }
            }
        }

        internal void PageReady()
        {
            RunOnUiThread(() =>
            {
                _pageReady = true;
                foreach (string js in _pendingJs) _web.EvaluateJavascript(js, null);
                _pendingJs.Clear();
            });
        }

        internal void RunJs(string js)
        {
            RunOnUiThread(() => { if (_pageReady) _web.EvaluateJavascript(js, null); else _pendingJs.Add(js); });
        }

        private void HandleIntent(Intent intent)
        {
            if (intent == null) return;
            var uris = new List<Android.Net.Uri>();
            try
            {
                if (intent.Action == Intent.ActionSend)
                {
                    var u = intent.GetParcelableExtra(Intent.ExtraStream) as Android.Net.Uri;
                    if (u != null) uris.Add(u);
                }
                else if (intent.Action == Intent.ActionSendMultiple)
                {
                    var list = intent.GetParcelableArrayListExtra(Intent.ExtraStream);
                    if (list != null) foreach (var o in list) if (o is Android.Net.Uri u) uris.Add(u);
                }
            }
            catch { }
            if (uris.Count > 0) { LoadPage("index.html"); ProcessUris(uris); }
        }

        internal void LaunchPicker(bool fromFiles)
        {
            try
            {
                Intent i;
                if (!fromFiles && Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu)
                {
                    i = new Intent(MediaStore.ActionPickImages);
                    int max = 30;
                    try { max = Math.Min(30, MediaStore.PickImagesMaxLimit); } catch { }
                    i.PutExtra(MediaStore.ExtraPickImagesMax, max);
                }
                else
                {
                    i = new Intent(Intent.ActionGetContent);
                    i.SetType("image/*");
                    i.AddCategory(Intent.CategoryOpenable);
                    i.PutExtra(Intent.ExtraAllowMultiple, true);
                }
                StartActivityForResult(i, ReqPick);
            }
            catch (Exception ex) { RunJs("kk.toast(" + Program.ToJson(Program.ErrText("打不开选择图片的窗口", ex)) + ", 'err')"); }
        }

        /// <summary>
        /// 删除手机相册里的图：交给系统（安卓 11 起放进相册自带的回收站，系统弹自己的确认框），删掉以后告诉网页从列表里拿掉。
        /// 只用于相册图库；看电脑的图时由电脑那边的回收站处理（网页直接请求电脑）。
        /// </summary>
        internal void StartGalleryDelete(string idsCsv)
        {
            try
            {
                var ids = new List<int>(); var uris = new List<Android.Net.Uri>();
                foreach (string part in (idsCsv ?? "").Split(','))
                {
                    int id; long mediaId;
                    if (!int.TryParse(part, out id) || (mediaId = Program.GalleryMediaId(id)) <= 0) continue;
                    ids.Add(id); uris.Add(ContentUris.WithAppendedId(Android.Provider.MediaStore.Images.Media.ExternalContentUri, mediaId));
                }
                if (uris.Count == 0) { RunJs("kk.toast('找不到要删的图', 'err')"); return; }
                if (Build.VERSION.SdkInt < BuildVersionCodes.R) { RunJs("kk.toast('删除要安卓 11 以上，请到系统相册里删', 'err')"); return; }
                var pi = Android.Provider.MediaStore.CreateTrashRequest(ContentResolver, uris, true);
                _trashIds = ids;
                StartIntentSenderForResult(pi.IntentSender, ReqTrash, null, 0, 0, 0);
            }
            catch (Exception ex) { RunJs("kk.toast(" + Program.ToJson(Program.ErrText("删除失败", ex)) + ", 'err')"); }
        }

        protected override void OnActivityResult(int requestCode, Result resultCode, Intent data)
        {
            base.OnActivityResult(requestCode, resultCode, data);
            if (requestCode == ReqTrash)
            {
                var ids = _trashIds; _trashIds = null;
                if (resultCode != Result.Ok || ids == null) return;   // 在系统确认框里点了取消
                Program.GalleryRemoveIds(ids);
                RunJs("kk.deleted(" + Program.ToJson(ids) + ")");
                return;
            }
            if (requestCode != ReqPick || resultCode != Result.Ok || data == null) return;
            var uris = new List<Android.Net.Uri>();
            if (data.ClipData != null) for (int k = 0; k < data.ClipData.ItemCount; k++) { var u = data.ClipData.GetItemAt(k).Uri; if (u != null) uris.Add(u); }
            else if (data.Data != null) uris.Add(data.Data);
            if (uris.Count > 0) ProcessUris(uris);
        }

        /// <summary>把选中 / 分享进来的图片拷到缓存目录，逐张解析，结果交给网页。</summary>
        private void ProcessUris(List<Android.Net.Uri> uris)
        {
            RunJs("kk.busy(" + uris.Count + ")");
            Task.Run(() =>
            {
                foreach (var uri in uris)
                {
                    string name = "图片";
                    try
                    {
                        name = QueryName(uri) ?? "图片";
                        string inDir = System.IO.Path.Combine(CacheDir.AbsolutePath, "in");
                        Directory.CreateDirectory(inDir);
                        int seq = System.Threading.Interlocked.Increment(ref _inputSeq);
                        string tmp = System.IO.Path.Combine(inDir, "in_" + seq + ".bin");
                        using (var src = ContentResolver.OpenInputStream(uri))
                        using (var dst = File.Create(tmp))
                        {
                            if (src == null) throw new IOException("读不了这张图");
                            src.CopyTo(dst);
                        }
                        string ext = ExtForMime(SniffMime(tmp));
                        string file = System.IO.Path.Combine(inDir, "in_" + seq + ext);
                        File.Move(tmp, file);
                        var img = Program.InspectFile(file, name);
                        RunJs("kk.addImage(" + Program.ToJson(img.Json) + ")");
                    }
                    catch (Exception ex)
                    {
                        RunJs("kk.toast(" + Program.ToJson(Program.ErrText("「" + name + "」读取失败", ex)) + ", 'err')");
                    }
                }
                RunJs("kk.busy(0)");
            });
        }

        private string QueryName(Android.Net.Uri uri)
        {
            try
            {
                using (ICursor c = ContentResolver.Query(uri, new[] { OpenableColumns.DisplayName }, null, null, null))
                    if (c != null && c.MoveToFirst()) { int idx = c.GetColumnIndex(OpenableColumns.DisplayName); if (idx >= 0) return c.GetString(idx); }
            }
            catch { }
            return uri.LastPathSegment;
        }

        internal static string SniffMime(string file)
        {
            using (var fs = File.OpenRead(file)) return SniffMime(fs);
        }

        internal static string SniffMime(System.IO.Stream s)
        {
            var head = new byte[64];
            int n = 0, k;
            while (n < head.Length && (k = s.Read(head, n, head.Length - n)) > 0) n += k;
            if (head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47) return "image/png";
            if (head[0] == 0x52 && head[1] == 0x49 && head[2] == 0x46 && head[3] == 0x46 && head[8] == 0x57 && head[9] == 0x45 && head[10] == 0x42 && head[11] == 0x50) return "image/webp";
            if (head[0] == 0xFF && head[1] == 0xD8) return "image/jpeg";
            if (head[0] == 'G' && head[1] == 'I' && head[2] == 'F') return "image/gif";
            if (head[0] == 'B' && head[1] == 'M') return "image/bmp";
            return FtypMime(head, n) ?? "application/octet-stream";
        }

        /// <summary>HEIC / AVIF：开头是一个 ftyp 盒子，里面列着主标记和几个兼容标记。有些 AVIF 的主标记写的是 mif1（和 HEIC 一样），所以列出来的都要看，先认 AVIF。</summary>
        private static string FtypMime(byte[] h, int n)
        {
            if (n < 12 || h[4] != 'f' || h[5] != 't' || h[6] != 'y' || h[7] != 'p') return null;
            long size = ((long)h[0] << 24) | ((long)h[1] << 16) | ((long)h[2] << 8) | h[3];
            int end = size < 12 || size > n ? n : (int)size;
            bool heic = false;
            for (int i = 8; i + 4 <= end; i += 4)
            {
                if (i == 12) continue;   // 第 12~15 字节是版本号，不是标记
                string b = System.Text.Encoding.ASCII.GetString(h, i, 4);
                if (b == "avif" || b == "avis") return "image/avif";
                if (b == "heic" || b == "heix" || b == "heim" || b == "heis" || b == "hevc" || b == "hevx" || b == "mif1" || b == "msf1") heic = true;
            }
            return heic ? "image/heic" : null;
        }

        internal static string ExtForMime(string mime)
        {
            switch (mime)
            {
                case "image/png": return ".png";
                case "image/webp": return ".webp";
                case "image/jpeg": return ".jpg";
                case "image/gif": return ".gif";
                case "image/bmp": return ".bmp";
                case "image/heic": return ".heic";
                case "image/avif": return ".avif";
                default: return ".img";
            }
        }

        /// <summary>按真实格式改正扩展名（QQ 常把 PNG / GIF 存成 .jpg）。</summary>
        internal static string FixName(string name, string mime)
        {
            string stem = System.IO.Path.GetFileNameWithoutExtension(name ?? "");
            if (string.IsNullOrEmpty(stem)) stem = "image";
            return Program.SafeFileName(stem) + ExtForMime(mime);
        }

        // ---------- 保存到相册（Pictures/扣扣米）、分享 ----------
        internal string SaveToGallery(string file, string name)
        {
            if (Build.VERSION.SdkInt < BuildVersionCodes.Q) throw new InvalidOperationException("需要安卓 10 或更新的系统");
            string mime = SniffMime(file);
            if (!mime.StartsWith("image/", StringComparison.Ordinal)) throw new IOException("手机相册不收这种格式的图");
            var values = new ContentValues();
            values.Put(MediaStore.IMediaColumns.DisplayName, FixName(name, mime));
            values.Put(MediaStore.IMediaColumns.MimeType, mime);
            values.Put(MediaStore.IMediaColumns.RelativePath, Android.OS.Environment.DirectoryPictures + "/扣扣米");
            values.Put(MediaStore.IMediaColumns.IsPending, 1);
            var uri = ContentResolver.Insert(MediaStore.Images.Media.ExternalContentUri, values);
            if (uri == null) throw new IOException("相册拒绝了保存");
            using (var os = ContentResolver.OpenOutputStream(uri))
            using (var fs = File.OpenRead(file)) fs.CopyTo(os);
            values.Clear();
            values.Put(MediaStore.IMediaColumns.IsPending, 0);
            ContentResolver.Update(uri, values, null, null);
            return "已保存到相册「扣扣米」";
        }

        internal void ShareFile(string file, string name)
        {
            string mime = SniffMime(file);
            string shareDir = System.IO.Path.Combine(CacheDir.AbsolutePath, "work", "share");
            Directory.CreateDirectory(shareDir);
            string fixedName = FixName(name, mime);
            CopyToShare(file, System.IO.Path.Combine(shareDir, fixedName));
            var uri = new Android.Net.Uri.Builder().Scheme("content").Authority(ShareFileProvider.Authority).AppendPath(fixedName).Build();
            RunOnUiThread(() =>
            {
                var send = new Intent(Intent.ActionSend);
                send.SetType(mime);
                send.PutExtra(Intent.ExtraStream, uri);
                send.AddFlags(ActivityFlags.GrantReadUriPermission);
                send.ClipData = ClipData.NewRawUri(fixedName, uri);
                StartActivity(Intent.CreateChooser(send, "分享图片"));
            });
        }

        /// <summary>
        /// 导入到 Takoma（同电脑版的按钮）：Takoma App 不接收别的 App 分享过来的图，所以把图放进剪贴板（原图，带参数）再打开 Takoma，
        /// 在 Takoma 里粘贴。剪贴板里是本 App 的只读文件地址，系统会临时允许粘贴的 App 读它。
        /// </summary>
        internal void ImportToTakoma(string file, string name)
        {
            string pkg = Program.TakomaPackage();
            if (pkg == null) { RunJs("kk.toast('手机上没有装 Takoma App', 'err')"); return; }
            string mime = SniffMime(file);
            string shareDir = System.IO.Path.Combine(CacheDir.AbsolutePath, "work", "share");
            Directory.CreateDirectory(shareDir);
            string fixedName = FixName(name, mime);
            CopyToShare(file, System.IO.Path.Combine(shareDir, fixedName));
            var uri = new Android.Net.Uri.Builder().Scheme("content").Authority(ShareFileProvider.Authority).AppendPath(fixedName).Build();
            RunOnUiThread(() =>
            {
                try
                {
                    var cm = (ClipboardManager)GetSystemService(ClipboardService);
                    // 同时带一段文字（文件名）：Takoma 的输入框只有剪贴板里有文字时长按才出「粘贴」，粘贴时它读的是里面的图片
                    cm.PrimaryClip = new ClipData(new ClipDescription(fixedName, new[] { mime, ClipDescription.MimetypeTextPlain }), new ClipData.Item(fixedName, null, uri));
                    var launch = PackageManager.GetLaunchIntentForPackage(pkg);
                    if (launch == null) { RunJs("kk.toast('打不开 Takoma App', 'err')"); return; }
                    launch.AddFlags(ActivityFlags.NewTask);
                    StartActivity(launch);
                    RunJs("kk.toast('图片已复制。在 Takoma 里点「图&参考」→「粘贴图片」，长按输入框选「粘贴」', 'ok')");
                }
                catch (Exception ex) { RunJs("kk.toast(" + Program.ToJson(Program.ErrText("打开 Takoma 失败", ex)) + ", 'err')"); }
            });
        }

        /// <summary>一次分享好几张（多选）：都拷到分享文件夹，用 ACTION_SEND_MULTIPLE 交给别的 App。</summary>
        internal void ShareFiles(List<KeyValuePair<string, string>> files)
        {
            string shareDir = System.IO.Path.Combine(CacheDir.AbsolutePath, "work", "share");
            Directory.CreateDirectory(shareDir);
            var uris = new List<IParcelable>();
            ClipData clip = null;
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in files)
            {
                string mime = SniffMime(kv.Key);
                string fixedName = FixName(kv.Value, mime);
                string stem = System.IO.Path.GetFileNameWithoutExtension(fixedName), ext = System.IO.Path.GetExtension(fixedName);
                for (int n = 2; !used.Add(fixedName); n++) fixedName = stem + "_" + n + ext;
                CopyToShare(kv.Key, System.IO.Path.Combine(shareDir, fixedName));
                var uri = new Android.Net.Uri.Builder().Scheme("content").Authority(ShareFileProvider.Authority).AppendPath(fixedName).Build();
                uris.Add(uri);
                if (clip == null) clip = ClipData.NewRawUri(fixedName, uri); else clip.AddItem(new ClipData.Item(uri));
            }
            if (uris.Count == 0) return;
            RunOnUiThread(() =>
            {
                var send = new Intent(Intent.ActionSendMultiple);
                send.SetType("image/*");
                send.PutParcelableArrayListExtra(Intent.ExtraStream, uris);
                send.AddFlags(ActivityFlags.GrantReadUriPermission);
                send.ClipData = clip;
                StartActivity(Intent.CreateChooser(send, "分享 " + uris.Count + " 张图片"));
            });
        }

        /// <summary>多选后的「分享 / 存到手机」：ids 用逗号隔开。</summary>
        internal void GalleryActionMulti(string ids, string what)
        {
            Task.Run(() =>
            {
                var list = new List<KeyValuePair<string, string>>();
                int fail = 0, saved = 0, still = 0;   // still = 做成混淆图时只取了第一帧的动图
                var idList = (ids ?? "").Split(',').Select(x => int.TryParse(x, out int n) ? n : -1).Where(n => n >= 0).Take(100).ToList();
                bool saving = what == "save" || what == "save_clean" || what == "save_tomato";
                string made = NewWorkDir();
                var temps = new List<string>();   // 每张图取出来的原图，全部弄完再删（分享原图时要用到最后）
                string doing = what == "share_tomato" || what == "save_tomato" ? "正在生成混淆图 " : what == "share_clean" || what == "save_clean" ? "正在去掉参数 " : saving ? "正在保存 " : "正在准备 ";
                RunJs("kk.toast(" + Program.ToJson(doing + idList.Count + " 张…") + ")");
                foreach (int id in idList)
                {
                    try
                    {
                        string name;
                        string f = GalleryFile(id, out name);
                        if (f == null) { fail++; continue; }
                        temps.Add(f);
                        // 每张图用自己的子文件夹：不同的图可能同名，长名字又会被截短（SafeFileName 最多留 80 个字），
                        // 以前在名字后面加编号，编号会被当成扩展名去掉或者被截掉，后一张就盖掉前一张，发出去全是同一张图
                        string own = System.IO.Path.Combine(made, id.ToString());
                        if (what == "save") { SaveToGallery(f, name); saved++; }
                        else if (what == "share_clean" || what == "save_clean")
                        {
                            string outName, err;
                            string c = Program.StripMetadata(f, own, name, out outName, out err);
                            if (c == null) { fail++; continue; }
                            if (what == "save_clean") { SaveToGallery(c, outName); saved++; }
                            else list.Add(new KeyValuePair<string, string>(c, outName));
                        }
                        else if (what == "share_tomato" || what == "save_tomato")
                        {
                            string err;
                            string c = Program.MakeScrambledFile(f, name, own, out err);
                            if (c == null) { fail++; continue; }
                            if (Program.IsAnimWebp(f)) still++;
                            string outName = System.IO.Path.GetFileName(c);
                            if (what == "save_tomato") { SaveToGallery(c, outName); saved++; }
                            else list.Add(new KeyValuePair<string, string>(c, outName));
                        }
                        else list.Add(new KeyValuePair<string, string>(f, name));
                    }
                    catch (Exception ex) { fail++; Program.ErrText("批量处理第 " + (fail + saved + list.Count) + " 张", ex); }   // 只为记进日志
                }
                if (saving) RunJs("kk.toast(" + Program.ToJson("已保存 " + saved + " 张" + (what == "save_tomato" ? "混淆图" : what == "save_clean" ? "去掉参数的图" : "") + "到相册「扣扣米」" + (still > 0 ? "，其中 " + still + " 张动图只取第一帧" : "") + (fail > 0 ? "，" + fail + " 张失败" : "")) + ", '" + (fail > 0 ? "err" : "ok") + "')");
                else if (list.Count > 0)
                {
                    try { ShareFiles(list); }
                    catch (Exception ex) { RunJs("kk.toast(" + Program.ToJson(Program.ErrText("分享失败", ex)) + ", 'err')"); DropWork(made, temps); return; }
                    if (fail > 0) RunJs("kk.toast(" + Program.ToJson(fail + " 张没处理成，只分享其余 " + list.Count + " 张") + ", 'err')");
                    else if (still > 0) RunJs("kk.toast(" + Program.ToJson(still + " 张动图只取第一帧做成了混淆图") + ", 'ok')");
                }
                else RunJs("kk.toast('取不到这些图', 'err')");
                DropWork(made, temps);
            });
        }

        internal void CopyText(string text)
        {
            RunOnUiThread(() =>
            {
                var cm = (ClipboardManager)GetSystemService(ClipboardService);
                cm.PrimaryClip = ClipData.NewPlainText("扣扣米", text ?? "");
            });
        }

        /// <summary>把下载好的新版 APK 交给系统安装（经自己的只读 ContentProvider，安装程序只拿到这一个文件的临时读取权限）。</summary>
        internal void LaunchApkInstall(string file)
        {
            RunOnUiThread(() =>
            {
                try
                {
                    var uri = new Android.Net.Uri.Builder().Scheme("content").Authority(ShareFileProvider.Authority).AppendPath(System.IO.Path.GetFileName(file)).Build();
                    var it = new Intent(Intent.ActionView);
                    it.SetDataAndType(uri, "application/vnd.android.package-archive");
                    it.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
                    StartActivity(it);
                }
                catch (Exception ex) { RunJs("kk.toast(" + Program.ToJson(Program.ErrText("打不开系统的安装程序", ex)) + ", 'err')"); }
            });
        }

        internal void OpenUrl(string url)
        {
            if (string.IsNullOrEmpty(url) || !(url.StartsWith("https://", StringComparison.Ordinal))) return;
            RunOnUiThread(() => { try { StartActivity(new Intent(Intent.ActionView, Android.Net.Uri.Parse(url))); } catch { } });
        }

        // ---------- 网页 → App ----------
        /// <summary>按状态栏 / 导航条 / 键盘的高度调整上下两条色条（左右的刘海、横屏导航条用整体留边）。</summary>
        private sealed class SystemBarInsets : Java.Lang.Object, View.IOnApplyWindowInsetsListener
        {
            private readonly View _top, _bottom;
            public SystemBarInsets(View top, View bottom) { _top = top; _bottom = bottom; }

            public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets)
            {
                var bars = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
                var ime = insets.GetInsets(WindowInsets.Type.Ime());
                SetHeight(_top, bars.Top);
                SetHeight(_bottom, Math.Max(bars.Bottom, ime.Bottom));
                v.SetPadding(bars.Left, 0, bars.Right, 0);
                return WindowInsets.Consumed;
            }

            private static void SetHeight(View view, int h)
            {
                var lp = view.LayoutParameters;
                if (lp != null && lp.Height != h) { lp.Height = h; view.LayoutParameters = lp; }
            }
        }

        private sealed class Bridge : Java.Lang.Object
        {
            private readonly MainActivity _a;
            public Bridge(MainActivity a) { _a = a; }

            [JavascriptInterface, Export("ready")]
            public void Ready() { _a.PageReady(); }

            [JavascriptInterface, Export("version")]
            public string Version()
            {
                try { return _a.PackageManager.GetPackageInfo(_a.PackageName, 0).VersionName; } catch { return ""; }
            }

            [JavascriptInterface, Export("pick")]
            public void Pick(string kind) { _a.RunOnUiThread(() => _a.LaunchPicker(kind == "file")); }

            [JavascriptInterface, Export("copyText")]
            public void CopyText(string text) { _a.CopyText(text); }

            [JavascriptInterface, Export("openUrl")]
            public void OpenUrl(string url) { _a.OpenUrl(url); }

            /// <summary>
            /// 图库的请求（和电脑版同名的 /api/...）：看手机相册时 App 自己回答，看电脑时转给电脑；/api/app/... 是 App 自己的（找电脑、配对、切换）。
            /// 回答一律当成文字交给网页（kk.resolveText，网页自己 JSON.parse），电脑发来的内容不会被当成脚本执行。
            /// </summary>
            [JavascriptInterface, Export("api")]
            public void Api(int reqId, string path, string body)
            {
                Task.Run(() =>
                {
                    string json;
                    try
                    {
                        string p = path ?? "";
                        var pc = Program.CurrentPc();
                        if (p.StartsWith("/api/app/", StringComparison.Ordinal)) json = Program.AppApi(p, body);
                        else if (p.StartsWith("/api/m/info", StringComparison.Ordinal)) json = Program.MobileInfoJson(pc);
                        else if (pc != null) json = Program.PcApi(pc, p, body);
                        else
                        {
                            if (p.StartsWith("/api/scan_status", StringComparison.Ordinal)) Program.GalleryRefresh(_a.PhotoPerm(), false);
                            json = Program.GalleryApi(p, body);
                        }
                    }
                    catch (Exception ex) { json = Program.ToJson(new Dictionary<string, object> { { "error", Program.ErrText("没成功", ex) } }); }
                    _a.RunJs("kk.resolveText(" + reqId + "," + Program.ToJson(json) + ")");
                });
            }

            [JavascriptInterface, Export("saveImage")]
            public void SaveImage(string id) { int n; if (int.TryParse(id, out n)) _a.GalleryAction(n, "save"); }

            /// <summary>图库看图页的操作（what 见 GalleryAction）。</summary>
            [JavascriptInterface, Export("galleryAct")]
            public void GalleryAct(string id, string what) { int n; if (int.TryParse(id, out n)) _a.GalleryAction(n, what ?? "share"); }

            /// <summary>多选后的操作：share / share_clean / save。</summary>
            [JavascriptInterface, Export("galleryActMulti")]
            public void GalleryActMulti(string ids, string what) { _a.GalleryActionMulti(ids, what ?? "share"); }

            /// <summary>手机上装没装 Takoma App（「选图看参数」页决定显不显示「导入到 Takoma」）。</summary>
            [JavascriptInterface, Export("hasTakoma")]
            public bool HasTakoma() { return Program.TakomaPackage() != null; }

            /// <summary>删除相册里的图（系统确认框 + 相册回收站）。</summary>
            [JavascriptInterface, Export("galleryDelete")]
            public void GalleryDelete(string ids) { _a.RunOnUiThread(() => _a.StartGalleryDelete(ids)); }

            [JavascriptInterface, Export("shareImages")]
            public void ShareImages(string ids) { _a.GalleryActionMulti(ids, "share"); }

            [JavascriptInterface, Export("saveImages")]
            public void SaveImages(string ids) { _a.GalleryActionMulti(ids, "save"); }

            [JavascriptInterface, Export("inspectImage")]
            public void InspectImage(string id) { int n; if (int.TryParse(id, out n)) _a.GalleryAction(n, "inspect"); }

            [JavascriptInterface, Export("requestPerm")]
            public void RequestPerm() { _a.RequestPhotos(); }

            [JavascriptInterface, Export("openSettings")]
            public void OpenSettings() { _a.OpenAppSettings(); }

            [JavascriptInterface, Export("shareImage")]
            public void ShareImage(string id) { int n; if (int.TryParse(id, out n)) _a.GalleryAction(n, "share"); }

            [JavascriptInterface, Export("openInspector")]
            public void OpenInspector() { _a.LoadPage("index.html"); }

            [JavascriptInterface, Export("openGallery")]
            public void OpenGallery() { _a.LoadPage("gallery.html"); }

            /// <summary>耗时操作：在后台做完后调用网页的 kk.resolve(reqId, 结果)。</summary>
            [JavascriptInterface, Export("call")]
            public void Call(int reqId, string method, int id)
            {
                Task.Run(() =>
                {
                    object result;
                    try { result = _a.DoCall(method, id); }
                    catch (Exception ex) { result = new Dictionary<string, object> { { "error", Program.ErrText("没成功", ex) } }; }
                    _a.RunJs("kk.resolve(" + reqId + "," + Program.ToJson(result) + ")");
                });
            }
        }

        private object DoCall(string method, int id)
        {
            var img = Program.GetImage(id);
            if (img == null) return new Dictionary<string, object> { { "error", "找不到这张图" } };
            string work = NewWorkDir();
            try { return DoCallIn(method, id, img, work); }
            finally { DropWork(work, new string[0]); }
        }

        private object DoCallIn(string method, int id, InspectedImage img, string workDir)
        {
            switch (method)
            {
                case "save":
                    return new Dictionary<string, object> { { "ok", true }, { "msg", SaveToGallery(img.ShownFile, img.Name) } };
                case "share":
                    ShareFile(img.ShownFile, img.Name);
                    return new Dictionary<string, object> { { "ok", true } };
                case "takoma":
                    ImportToTakoma(img.ShownFile, img.Name);
                    return new Dictionary<string, object> { { "ok", true } };
                case "shareClean":
                    {
                        string outName, err;
                        string c = Program.StripMetadata(img.ShownFile, workDir, img.Name, out outName, out err);
                        if (c == null) return new Dictionary<string, object> { { "error", err } };
                        ShareFile(c, outName);
                        return new Dictionary<string, object> { { "ok", true } };
                    }
                case "saveClean":   // 去掉参数后存到相册
                    {
                        string outName, err;
                        string c = Program.StripMetadata(img.ShownFile, workDir, img.Name, out outName, out err);
                        if (c == null) return new Dictionary<string, object> { { "error", err } };
                        return new Dictionary<string, object> { { "ok", true }, { "msg", SaveToGallery(c, outName).Replace("已保存", "去掉参数的图已保存") } };
                    }
                case "shareScrambled":
                case "saveScrambled":
                    {
                        string msg;
                        string f = Program.MakeScrambled(id, workDir, out msg);
                        if (f == null) return new Dictionary<string, object> { { "error", msg } };
                        bool still = Program.IsAnimWebp(img.ShownFile);
                        if (method == "shareScrambled") { ShareFile(f, System.IO.Path.GetFileName(f)); return new Dictionary<string, object> { { "ok", true }, { "msg", still ? "动图只取第一帧做成了混淆图" : "" } }; }
                        return new Dictionary<string, object> { { "ok", true }, { "msg", SaveToGallery(f, System.IO.Path.GetFileName(f)) + (still ? "（动图只取第一帧）" : "") } };
                    }
                case "toggleUntomato":
                    {
                        string msg;
                        var ni = Program.ToggleManualUntomato(id, out msg);
                        if (ni == null) return new Dictionary<string, object> { { "error", msg } };
                        return new Dictionary<string, object> { { "ok", true }, { "msg", msg }, { "item", ni.Json } };
                    }
                default:
                    return new Dictionary<string, object> { { "error", "不认识的操作：" + method } };
            }
        }

        // ---------- 本地地址 https://app.kokomi.local/：页面来自 Assets/www，图片来自缓存 ----------
        private sealed class LocalClient : WebViewClient
        {
            private readonly MainActivity _a;
            public LocalClient(MainActivity a) { _a = a; }

            public override void OnPageStarted(WebView view, string url, Bitmap favicon)
            {
                base.OnPageStarted(view, url, favicon);
                var u = Android.Net.Uri.Parse(url ?? "");
                if (u.Host == Host) _a.PageStarted((u.Path ?? "").TrimStart('/'));
            }

            // 网页的渲染进程崩了（比如全屏看超大原图时内存不够）：默认整个 App 跟着退出；这里改成重新打开这一页
            public override bool OnRenderProcessGone(WebView view, RenderProcessGoneDetail detail)
            {
                Android.Util.Log.Warn("Kokomi", "网页渲染进程退出了（" + (detail != null && detail.DidCrash() ? "崩溃" : "被系统回收") + "），重新打开");
                _a.RunOnUiThread(() => { try { _a.Recreate(); } catch { } });
                return true;
            }

            public override bool ShouldOverrideUrlLoading(WebView view, IWebResourceRequest request)
            {
                var u = request.Url;
                if (u != null && u.Host == Host) return false;
                if (u != null && u.Scheme == "https") _a.OpenUrl(u.ToString());
                return true;
            }

            public override WebResourceResponse ShouldInterceptRequest(WebView view, IWebResourceRequest request)
            {
                var u = request.Url;
                if (u == null || u.Host != Host) return base.ShouldInterceptRequest(view, request);
                return Answer(u, false);
            }

            /// <summary>打开网页之前，先由一个线程把「回答网页要的文件」这条路走一遍。
            /// .NET 安卓运行环境（Mono，ARM64）有个毛病：临时编译的代码头一次被用到时要改写跳转地址，这时别的线程正好也在用，
            /// 会拿到半新半旧的地址，整个 App 直接退出（dotnet/runtime 的 136582 号问题，10.0.15 还没修）。
            /// 网页一打开就有五六条线程同时来要小图，正好撞上，实测打开一百来次闪退一次。先走一遍，地址就都定好了，之后不再改写。
            /// 另外 csproj 里关了 AndroidEnableProfiledAot（全部代码提前编译），临时编译的本来就少了很多。这两处不要去掉。</summary>
            internal void WarmUp()
            {
                try
                {
                    foreach (string q in new[] { "/api/thumb?id=-1", "/api/img?id=-1&raw=1", "/img/-1", "/favicon.ico" })
                        Answer(Android.Net.Uri.Parse("https://" + Host + q), true)?.Dispose();
                    using (var resp = Reply("image/png", new MemoryStream(new byte[16]), "no-store"))
                    using (var st = resp.Data) { var buf = new byte[8]; while (st != null && st.Read(buf, 0, buf.Length) > 0) { } }
                    SniffMime(new MemoryStream(System.Text.Encoding.ASCII.GetBytes("\0\0\0\u0010ftypmif1\0\0\0\0")));
                    Program.HeicWarmUp();
                }
                catch (Exception ex) { Android.Util.Log.Warn("Kokomi", "先走一遍网页请求：" + ex.Message); }
            }

            private static WebResourceResponse Reply(string mime, Stream st, string cache)
            {
                var resp = new WebResourceResponse(mime, null, st);
                resp.ResponseHeaders = new Dictionary<string, string> { { "Cache-Control", cache } };
                return resp;
            }

            private WebResourceResponse Answer(Android.Net.Uri u, bool warm)   // warm = 只是先走一遍（在主线程上，不能去连电脑）
            {
                string path = u.Path ?? "/";
                try
                {
                    if (path.StartsWith("/img/", StringComparison.Ordinal))
                    {
                        int id;
                        if (int.TryParse(path.Substring(5), out id))
                        {
                            var img = Program.GetImage(id);
                            if (img != null && File.Exists(img.ShownFile))
                            {
                                string kind = SniffMime(img.ShownFile);
                                Stream jpg = kind == "image/heic" ? Program.HeicToJpeg(() => ImageDecoder.CreateSource(new Java.IO.File(img.ShownFile))) : null;   // 网页组件不会解 HEIC
                                return jpg != null ? Reply("image/jpeg", jpg, "no-store") : Reply(kind, File.OpenRead(img.ShownFile), "no-store");
                            }
                        }
                        return new WebResourceResponse("text/plain", "utf-8", 404, "Not Found", null, new MemoryStream(new byte[0]));
                    }
                    if (path == "/" || path == "/index.html")
                        return new WebResourceResponse("text/html", "utf-8", _a.Assets.Open("www/index.html"));
                    if (path == "/gallery.html")
                        return new WebResourceResponse("text/html", "utf-8", _a.Assets.Open("www/gallery.html"));
                    if (path == "/api/thumb" || path == "/api/img")
                    {
                        int id;
                        if (int.TryParse(u.GetQueryParameter("id") ?? "", out id))
                        {
                            string mime, fname;
                            var pc = warm ? null : Program.CurrentPc();
                            Stream st = pc != null ? Program.PcStream(pc, path + "?" + u.EncodedQuery, out mime, out fname)
                                : path == "/api/thumb" ? Program.GalleryThumb(id, out mime) : Program.GalleryImageForWeb(id, out mime, u.GetQueryParameter("raw") == "1");
                            if (st != null)
                                return Reply(mime, st, path == "/api/thumb" ? "max-age=86400" : "no-store");
                        }
                        return new WebResourceResponse("text/plain", "utf-8", 404, "Not Found", null, new MemoryStream(new byte[0]));
                    }
                    if (path == "/favicon.ico") return new WebResourceResponse("text/plain", "utf-8", 404, "Not Found", null, new MemoryStream(new byte[0]));
                }
                catch { }
                return new WebResourceResponse("text/plain", "utf-8", 404, "Not Found", null, new MemoryStream(new byte[0]));
            }
        }
    }

    /// <summary>把缓存里要分享的图片交给 QQ / 微信等（只读，只认 cache/work/share 里的文件）。</summary>
    [ContentProvider(new[] { Authority }, Exported = false, GrantUriPermissions = true)]
    public class ShareFileProvider : ContentProvider
    {
#if KOKOMI_TEST
        public const string Authority = "com.kokomichan.imagefinder.test.files";   // 测试版和正式版并排装，地址不能一样
#else
        public const string Authority = "com.kokomichan.imagefinder.files";
#endif

        private string Resolve(Android.Net.Uri uri)
        {
            string name = uri?.LastPathSegment;
            if (string.IsNullOrEmpty(name) || name.Contains('/') || name.Contains('\\') || name == ".." || name == ".") return null;   // 没有斜杠就跳不出这个文件夹；名字中间连着两个点（「silver hair....png」）是正常的
            // 新版安装包（AppUpdate.cs 下载到 cache/update）；其它是要分享的图片
            string dir = name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) ? System.IO.Path.Combine(Context.CacheDir.AbsolutePath, "update")
                : System.IO.Path.Combine(Context.CacheDir.AbsolutePath, "work", "share");
            string f = System.IO.Path.Combine(dir, name);
            return File.Exists(f) ? f : null;
        }

        public override bool OnCreate() { return true; }

        public override ICursor Query(Android.Net.Uri uri, string[] projection, string selection, string[] selectionArgs, string sortOrder)
        {
            string f = Resolve(uri);
            if (f == null) return null;
            var cols = projection ?? new[] { OpenableColumns.DisplayName, OpenableColumns.Size };
            var mc = new MatrixCursor(cols, 1);
            var row = new Java.Lang.Object[cols.Length];
            for (int k = 0; k < cols.Length; k++)
            {
                if (cols[k] == OpenableColumns.DisplayName) row[k] = System.IO.Path.GetFileName(f);
                else if (cols[k] == OpenableColumns.Size) row[k] = new Java.Lang.Long(new FileInfo(f).Length);
                else row[k] = null;
            }
            mc.AddRow(row);
            return mc;
        }

        public override string GetType(Android.Net.Uri uri)
        {
            string f = Resolve(uri);
            if (f != null && f.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)) return "application/vnd.android.package-archive";
            return f == null ? null : MainActivity.SniffMime(f);
        }

        public override ParcelFileDescriptor OpenFile(Android.Net.Uri uri, string mode)
        {
            string f = Resolve(uri);
            if (f == null) throw new Java.IO.FileNotFoundException(uri?.ToString());
            return ParcelFileDescriptor.Open(new Java.IO.File(f), ParcelFileMode.ReadOnly);
        }

        public override Android.Net.Uri Insert(Android.Net.Uri uri, ContentValues values) { return null; }
        public override int Delete(Android.Net.Uri uri, string selection, string[] selectionArgs) { return 0; }
        public override int Update(Android.Net.Uri uri, ContentValues values, string selection, string[] selectionArgs) { return 0; }
    }
}
