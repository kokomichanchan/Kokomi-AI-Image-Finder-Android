<p align="center"><img src="docs/images/banner.png" alt="扣扣米原图检索器 · 安卓版"></p>

<p align="center">
<b>在手机上看 AI 生成图片的提示词和参数</b><br>
手机相册就是图库 · 混淆图自动还原 · 分享时可以去掉参数 · 连上电脑翻整个图库
</p>

<p align="center">
<a href="https://github.com/kokomichanchan/Kokomi-AI-Image-Finder-Android/releases/latest"><b>⬇ 下载 APK（GitHub）</b></a>
&nbsp;·&nbsp;
<a href="https://gitee.com/kokomichan/Kokomi-AI-Image-Finder-Android/releases"><b>⬇ 下载 APK（Gitee 国内镜像）</b></a>
&nbsp;·&nbsp;
<a href="https://github.com/kokomichanchan/Kokomi-AI-Image-Finder"><b>💻 电脑版（Windows）</b></a>
</p>

<p align="center">免费 · <a href="LICENSE">开源（GPL-3.0）</a> · 安卓 7.0 以上（64 位）· 没有广告 · 图片不会上传到任何地方</p>

## 有什么功能

- 🖼️ **手机相册就是图库**：自动读出相册里每张 AI 图的提示词、模型和参数（NovelAI、ComfyUI、WebUI 等，藏在像素里的参数也读得出）
- 🔎 **筛选和搜索**：按来源、模型、相册文件夹筛选，搜提示词，只看星标
- 🎛️ **认出 NAI 怎么出的图**：图生图、局部重绘、放大增强、精准参考、Vibe，都能单独筛出来
- 📝 **提示词和参数**：正向、负向、角色词分开，带 token 数，一键复制
- 📤 **分享时选带不带参数**：「去掉参数再分享」会把藏在像素里的参数也清干净
- 🍅 **小番茄混淆**：收到的混淆图自动还原，也能生成混淆图发出去
- 🧩 **找相似图**：压缩过、转过、翻转过的同一张图都能找出来
- 🚫 **过滤图**：参数被换成 `👻👻👻`、`Cleaned` 这类占位内容的图，可以单独收起来
- ✅ **多选批量处理**：星标、分享、删除、存混淆图、去掉参数
- 🔍 **选图看参数**：不给相册权限也能用，选一张图或从别的 App 分享进来
- 💻 **连上电脑看图库**：同一个 Wi-Fi 里翻[电脑版检索器](https://github.com/kokomichanchan/Kokomi-AI-Image-Finder)的整个图库，还能把原图存到手机；电脑版 v2.0 起能看相同的图、同提示词的图

![手机相册图库](docs/images/phones-album.png)

![分享、混淆图、找相似图](docs/images/phones-share.png)

![连上电脑看图库](docs/images/phones-remote.png)

## 安装

1. 在 [GitHub](https://github.com/kokomichanchan/Kokomi-AI-Image-Finder-Android/releases/latest) 或 [Gitee](https://gitee.com/kokomichan/Kokomi-AI-Image-Finder-Android/releases) 下载 `Kokomi-AI-Image-Finder-Android-v版本号.apk`，在手机上点开安装（第一次要按提示允许「安装未知来源的应用」）。
2. 打开 App，点「允许读取相册」。也可以只允许一部分照片，或者不允许、只用「选图看参数」。

「存到相册」需要安卓 10 以上，「删除」需要安卓 11 以上（删掉的图进手机相册自带的回收站）。

**以后更新**：App 每天会看一眼有没有新版本，有的话左上角图标上出现小红点；点左上角图标 →「关于扣扣米」→「下载并安装」。也可以手动下载新的 APK 覆盖安装。更新不会删掉星标、配对过的电脑和设置。

## 连接电脑

1. 电脑版检索器（v1.49 或更新）里打开「手机访问…」：v1.50 起在顶栏的「手机」按钮里，v1.49 在「选项」里。
2. App 里点左上角图库名 →「连接电脑…」，会自动在 Wi-Fi 里找到电脑。
3. 输入电脑上显示的 6 位配对码。配对一次就行，电脑换了地址也不用重配。

## 隐私

- 读参数、还原混淆图、去掉参数、找相似图，全都在手机上完成，**图片不会上传到任何地方**。
- 联网只用来连接你自己的电脑（局域网里）和检查更新。没有广告，没有统计。
- 卸载 App 不会影响相册里的照片。

## 其它

- **和电脑版的关系**：读参数、混淆、找相似图用的是和电脑版同一份代码；电脑版功能更全，两个版本各自更新。
- **开源**：[GPL-3.0](LICENSE)。图标和介绍图里的扣扣米形象版权归原作者，不在开源授权范围内。
- **自己编译**：`KokomiViewer/` 是 App，`shared/` 是从电脑版复制过来的共用代码（读元数据、混淆、找相似图、手机网页）。需要 .NET 10 SDK（装上 android 工作负载）、JDK 17 和 Android SDK，运行 `build_android.ps1 -Tools <放这三样的文件夹>`，或者直接 `dotnet build KokomiViewer -f net10.0-android`。
- **反馈**：在 Issues 里提，说明手机型号、安卓版本和 App 版本。
- **开发者**：kokomichanchan（作者）、Claude（Anthropic 的 AI，参与编写和审查代码、文档）、[Gemini](https://github.com/gemini-code-assist)（Google 的 AI，参与协助开发与维护）、[Codex](https://github.com/codex)（OpenAI 的 AI，参与协助开发与维护）

> 截图里的图片是演示用图，提示词和参数是演示数据。
