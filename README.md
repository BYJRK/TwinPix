# TwinPix

**English** | [简体中文](./README.zh-CN.md)

**A fast, accurate, and safe desktop tool for finding and cleaning duplicate or similar images locally.**

Whether an image was converted to another format, compressed or resized, or captured across burst shots, TwinPix finds matching photos in seconds, lets you inspect them side by side, and safely moves unwanted copies to the system Recycle Bin.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/results-dark.webp">
  <img src="docs/images/results-light.webp" alt="TwinPix results: copies of the same image in different formats and sizes grouped together, with the recommended one to keep">
</picture>

## Why TwinPix

- **100+ Image Formats Out of the Box**: Natively reads JPG, PNG, WebP, AVIF, JXL, HEIC, GIF, TIFF, PSD, and common camera RAW files with no pre-conversion required.
- **Exact & Visual Similarity Matching**: Combines perceptual similarity matching with exact duplicate detection. Pick a preset (Strict / Recommended / Loose) or fine-tune the similarity threshold to catch re-encoded, resized, or format-converted duplicates.
- **Find Similar Shots with On-Device AI**: Groups burst shots and photos of the same scene by content, even when the framing or orientation differs, so you can keep the best one. Download the model (about 23 MB) with one click on first use; after that it runs entirely offline, and your photos are never uploaded.
- **Fast, Native, Zero Runtime Setup**: Compiled natively with multi-threaded scanning—no separate runtime installation needed, built to handle large local photo libraries quickly.
- **Effortless Review & Side-by-Side Comparison**:
  - Groups similar images row by row and automatically recommends the best copy to keep (e.g., highest resolution).
  - Click any card to toggle Keep / Recycle, or click `ⓘ` to inspect full path, dimensions, and file size.
  - Hover a thumbnail and click the zoom button for full-screen side-by-side comparison with **synchronized zoom & pan**, plus `←` / `→` keyboard switching. Clean or ignore the group right there and move straight on to the next one.
  - Cull burst shots quickly: pick any shot from the filmstrip, press `1` / `2` to keep only the left / right one, and use `↑` / `↓` to move between groups. Resize list thumbnails from 50% to 250% with the zoom buttons or `Ctrl` + mouse wheel.
- **Safe by Default**: Every removed image—whether from a single group or a bulk cleanup—is **moved to the system Recycle Bin**, never permanently deleted.
- **Polished Experience & Auto-Updates**: Supports Light, Dark, and System themes, remembers your preferences, and includes one-click delta updates in the installed version.

## Screenshots

**Find similar shots**: Burst shots and photos of the same scene are grouped together, even across portrait and landscape framing.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/similar-dark.webp">
  <img src="docs/images/similar-light.webp" alt="Photos of the same scene grouped by content, with the scan settings expanded">
</picture>

**Compare side by side**: Zoom both photos in sync and work through the group from the filmstrip.

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/compare-dark.webp">
  <img src="docs/images/compare-light.webp" alt="Two photos compared side by side in full screen, with the rest of the group in a filmstrip below">
</picture>

<sub>The interface is currently available in Simplified Chinese only. Sample photos from Unsplash.</sub>

## Download & Install

Get the latest release for **Windows 10 / 11 (x64)** from the [**Releases page**](https://github.com/BYJRK/TwinPix/releases/latest):

- **Installer (Recommended)**: Download and run `TwinPix-win-Setup.exe` for one-click installation, shortcuts, and automatic delta updates.
- **Portable**: Download `TwinPix-win-Portable.zip`, extract, and run directly with no installation.

## Quick Start

1. **Add Images**: Click the top-left buttons to add images or folders, or drag and drop them directly into the window.
2. **Scan**: Click the Play button in the top-right corner. To adjust sensitivity, matching mode, or keep rules, click the summary pill next to it to expand settings.
3. **Review & Clean**: Verify the recommended keeps (click any card to toggle), then clean/ignore individual groups or move all unselected duplicates to the Recycle Bin in one click.

> **Tip**: Your theme, scan preferences, and update settings are saved automatically to `%LocalAppData%\TwinPix\settings.toml`. With hash caching enabled, unchanged images are skipped on later scans; you can clear the cache from the scan settings at any time.

---

## Building from Source

For contributors who want to build or package TwinPix locally (built with .NET 11, Avalonia 12 Fluent 2, Magick.NET, and Velopack):

Prerequisites: **.NET 11 SDK** (plus the Visual Studio C++ Desktop Development workload on Windows for NativeAOT builds) and [Task](https://taskfile.dev/).

```powershell
# Restore NuGet packages and local tools (including Velopack CLI)
task restore

# Run in Debug mode
task run

# Publish a self-contained NativeAOT binary (output: publish/)
task publish-aot

# Build installer and portable packages (output: Releases/)
task pack
```
