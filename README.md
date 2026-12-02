# TwinPix

**TwinPix** 是一款基于 **.NET 11**、**Avalonia 12.2（Fluent 2 主题）** 与 **Magick.NET** 开发的高性能图片重复检查与去重工具。

## 核心特性

- **广泛的格式兼容**：原生支持 WebP、JXL、AVIF、HEIC、PNG、JPG、BMP、GIF、TIFF、PSD 及常见相机 RAW 等百余种图片格式。
- **多种查重算法**：默认使用 `PHash`（感知哈希），并提供 `DHash`、`MHash`、`AHash` 与 `Exact`（精确匹配），支持自由调节相似度阈值。
- **高性能原生运行**：采用多线程并行扫描与 SIMD / AVX2 指令集加速，支持 NativeAOT 原生编译发布。
- **逐行比对与智能推荐**：相似图片按组逐行展示，默认按最高分辨率自动推荐保留项，单击卡片即可切换保留，ⓘ 按钮可查看完整路径等详细信息；悬停缩略图点击放大镜进入全屏并排对比，滚轮缩放、拖动平移左右同步，←/→ 切换组内对比图。
- **安全清理机制**：支持按行单独删除/忽略或全局批量清理，筛除的图片均移至系统回收站，避免误删丢失。
- **深色模式**：可在跟随系统、浅色、深色之间切换。
- **记住偏好设置**：主题与检查参数（算法、阈值、默认推荐策略、子文件夹与宽高比选项）自动保存到 `%LocalAppData%\TwinPix\settings.toml`，可直接手动编辑。

## 技术栈

- `.NET 11` / C# / NativeAOT
- `Avalonia 12.2`（官方 `Avalonia.Themes.Fluent2`）+ `CommunityToolkit.Mvvm`
- `Magick.NET` + `Magick.NET.AvaloniaMediaImaging`
- `System.Numerics.Tensors` + `System.IO.Hashing`

## 构建与发布

需要安装 **.NET 11 SDK**（Windows 下执行 NativeAOT 发布需安装 Visual Studio C++ 桌面开发工具链）。

```powershell
# 还原依赖与本地工具（含 Velopack CLI）
task restore

# 开发调试运行
dotnet run --project TwinPix/TwinPix.csproj

# NativeAOT 原生发布（Windows x64）
task publish-aot

# 生成 Velopack 安装包与便携版（默认读取 TwinPix.csproj 中的 Version）
task pack

# 指定版本号打包
task pack VERSION=0.2.0
```

NativeAOT 发布产物位于 `publish/`，Velopack 打包产物（`TwinPix-win-Setup.exe`、`TwinPix-win-Portable.zip` 及更新清单文件）位于 `Releases/`。

## 使用说明

1. 点击左上角图标或直接拖入多个图片、文件夹；
2. 按需展开右上角设置面板调整算法、相似度阈值或默认保留策略（默认 `PHash · 92%`）；
3. 点击运行按钮开始扫描；
4. 核对每行自动推荐勾选的保留图片，通过单行右上角的「删除 / 忽略」或窗口右下角的批量删除按钮将未勾选图片移至回收站。
