# 桃映 MomoView 源码

Windows 图片加视频综合浏览器，便携版。C# WPF + .NET 10 LTS，
视频走 libmpv，图片 SkiaSharp 快路 + Magick.NET 兜底（HEIC/AVIF/TIFF），
EXIF 用 MetadataExtractor。

## 结构

- `MainWindow.xaml(.cs)` 主窗口与全部交互逻辑
- `App.xaml(.cs)` 单实例（命名管道转发打开请求）、全局异常处理
- `Services/ImageService.cs` 图片解码双路 + GIF/WebP 逐帧动画
- `Services/MpvPlayer.cs` libmpv P/Invoke 封装 + 子窗口宿主
- `Services/Association.cs` 文件关联（仅用户点「设为默认」时写 HKCU）
- `Services/ExifService.cs` EXIF 面板文本
- `Services/MediaTypes.cs` 格式清单 + 按文件头识别（.jfif 按 JPEG）
- `Services/Settings.cs` / `AppPaths.cs` 便携设置与日志（程序文件夹 Data/）
- `docs/` 随包文档（使用说明、自测清单、Licenses）

## 自己重新发布（Windows）

1. 装 .NET 10 SDK。
2. 从 zhongfly/mpv-winbuild releases 下载 `mpv-dev-lgpl-x86_64`（不要 v3 版），
   取出 `libmpv-2.dll` 放到本目录 `native\` 下。
3. PowerShell 运行 `.\build.ps1`，产物在 `publish\MomoView\`，
   整个文件夹拷到 D 盘双击 `MomoView.exe` 即用。

## 注意

- libmpv-2.dll 必须和 MomoView.exe 同文件夹，不要单独拷走 exe。
- v0.6 起支持佳能 CR2/CR3 内嵌 JPEG 预览（Services/RawPreview.cs，
  CR2 解析 TIFF IFD 链，CR3 解析 PRVW 盒，失败兜底扫描 JPEG 段）。
