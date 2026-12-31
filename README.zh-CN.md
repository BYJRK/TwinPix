# TwinPix

[English](./README.md) | **简体中文**

**快、准、安全的本地图片查重与去重工具。**

无论是同一张图转成了不同格式、被压缩缩放过，还是相册里留下的连拍近似照片，TwinPix 都能帮你快速找出来、直观并排对比，并将多余副本安全移至系统回收站。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/results-dark.webp">
  <img src="docs/images/results-light.webp" alt="TwinPix 查重结果：同一张图的不同格式与尺寸归为一组，并标出推荐保留项">
</picture>

## 为什么选择 TwinPix

- **百余种图片格式直接扫**：原生支持 JPG、PNG、WebP、AVIF、JXL、HEIC、GIF、TIFF、PSD 及常见相机 RAW，无需提前转码。
- **不仅找完全相同的图**：同时支持感知相似度比对与精确匹配，可自由调整灵敏度（严格 / 推荐 / 宽松或自定义阈值），轻松识别跨格式转换、重新压缩与缩放后的同源图片。
- **本地 AI 查找相似照片**：按画面内容将连拍或同一场景的照片归为一组，构图、横竖方向不同也能识别，方便从中挑选最满意的一张。首次使用时在应用内一键下载识别模型（约 23 MB），之后全程离线运行，照片不会上传。
- **快且轻量，开箱即用**：原生编译、多线程并行计算，无需预装任何运行库，大批量本地图库也能高速完成扫描。
- **顺手的筛选与细节对比**：
  - 相似图片按组逐行排列，自动按高分辨率等规则为你预选推荐保留项；
  - 单击卡片即可切换「保留 / 待删」，点击 `ⓘ` 查看完整路径、分辨率与文件大小；
  - 悬停缩略图点击放大镜进入全屏并排对比，支持**左右同步缩放与拖动**，按 `←` / `→` 快速切换同组图片；可直接删除或忽略当前组，并自动进入下一组。
  - 快速筛选连拍废片：在缩略图条中任选一张对比，按 `1` / `2` 只保留左图 / 右图，按 `↑` / `↓` 切换组；列表缩略图可用放大镜按钮或 `Ctrl` + 滚轮在 50%～250% 之间缩放。
- **绝不永久误删**：无论是单组清理还是全局批量清理，所有筛除的图片一律**移至系统回收站**，随时可以找回。
- **原生体验与自动更新**：适配浅色、深色及跟随系统主题，记住你的常用设置；安装版支持一键检测并增量更新到最新版本。

## 界面预览

**查找相似照片**：连拍与同一场景的照片归为一组，横竖构图不同也能识别。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/similar-dark.webp">
  <img src="docs/images/similar-light.webp" alt="按画面内容将同一场景的照片归为一组，上方为展开的检查参数">
</picture>

**并排对比**：左右同步缩放，在缩略图条中逐张比较并挑选。

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/compare-dark.webp">
  <img src="docs/images/compare-light.webp" alt="全屏并排对比两张照片，底部为同组图片的缩略图条">
</picture>

<sub>示例照片来自 Unsplash。</sub>

## 下载与安装

前往 [**Releases 页面**](https://github.com/BYJRK/TwinPix/releases/latest) 下载适用于 **Windows 10 / 11 (x64)** 的最新版本：

- **安装版（推荐）**：下载 `TwinPix-win-Setup.exe`，双击即可自动完成安装并创建快捷方式，支持后续应用内自动检查与增量更新。
- **便携版**：下载 `TwinPix-win-Portable.zip`，解压后直接运行，无需安装。

## 快速上手

1. **导入图片**：点击左上角添加图片或文件夹，也可以直接把多个文件/文件夹拖进窗口。
2. **开始查重**：直接点击右上角播放按钮即可扫描；如需微调灵敏度、查重方式或自动保留规则，点击旁边的参数摘要展开设置。
3. **核对并清理**：检查每组默认勾选的保留项，单击卡片可随时调整；确认无误后，可按组清理/忽略，或点击右下角按钮一键将未勾选图片移至回收站。

> **小提示**：你的主题、查重偏好与自动更新设置会自动保存在 `%LocalAppData%\TwinPix\settings.toml`，重启后无需重新配置。开启「缓存哈希」后，再次扫描时会跳过未改动的图片，缓存可随时在检查参数中清除。

---

## 从源码构建

面向希望自行编译或参与开发的贡献者（基于 .NET 11、Avalonia 12 Fluent 2、Magick.NET 与 Velopack）：

环境要求：**.NET 11 SDK**（在 Windows 下执行 NativeAOT 发布需安装 Visual Studio C++ 桌面开发工具链），推荐使用 [Task](https://taskfile.dev/)。

```powershell
# 还原依赖与本地工具（含 Velopack CLI）
task restore

# 开发调试运行
task run

# NativeAOT 原生发布（输出至 publish/）
task publish-aot

# 生成安装包与便携版（输出至 Releases/）
task pack
```
