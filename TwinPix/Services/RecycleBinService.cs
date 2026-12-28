using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TwinPix.Services;

public sealed record RecycleOperationResult(
    IReadOnlyList<string> SucceededPaths,
    IReadOnlyList<(string Path, string Error)> FailedPaths,
    long ReclaimedBytes);

/// <summary>
/// 原生 NativeAOT 友好的系统回收站服务（Windows 下采用 LibraryImport + SHFileOperationW 批量原语，附跨平台 Trash 支持）。
/// </summary>
public static partial class RecycleBinService
{
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    // 64 位 Windows 下 shellapi.h 的 SHFILEOPSTRUCTW 使用默认自然对齐（Pack = 8）
    [StructLayout(LayoutKind.Sequential)]
    private struct SHFILEOPSTRUCT64
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        public IntPtr pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public IntPtr lpszProgressTitle;
    }

    // 32 位 Windows 下 shellapi.h 使用 Pack = 1
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct SHFILEOPSTRUCT32
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        public IntPtr pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public IntPtr lpszProgressTitle;
    }

    [LibraryImport("shell32.dll", EntryPoint = "SHFileOperationW")]
    private static partial int SHFileOperation64(ref SHFILEOPSTRUCT64 lpFileOp);

    [LibraryImport("shell32.dll", EntryPoint = "SHFileOperationW")]
    private static partial int SHFileOperation32(ref SHFILEOPSTRUCT32 lpFileOp);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint ILCreateFromPathW(string pszPath);

    [LibraryImport("shell32.dll")]
    private static partial void ILFree(nint pidl);

    [LibraryImport("shell32.dll")]
    private static partial int SHOpenFolderAndSelectItems(nint pidlFolder, uint cidl, nint apidl, uint dwFlags);

    public static Task<RecycleOperationResult> MoveToRecycleBinAsync(
        IReadOnlyList<(string FilePath, long SizeBytes)> items,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => MoveToRecycleBinCore(items, cancellationToken), cancellationToken);
    }

    private static RecycleOperationResult MoveToRecycleBinCore(
        IReadOnlyList<(string FilePath, long SizeBytes)> items,
        CancellationToken cancellationToken)
    {
        var succeeded = new List<string>(items.Count);
        var failed = new List<(string Path, string Error)>();
        long reclaimedBytes = 0;

        if (items.Count == 0)
        {
            return new RecycleOperationResult(succeeded, failed, 0);
        }

        if (OperatingSystem.IsWindows())
        {
            // 按批次（每批最多 200 个文件）通过单次系统调用批量送入回收站，兼顾极速性能与失败隔离恢复
            const int BatchSize = 200;
            var existingBatch = new List<(string FilePath, long SizeBytes)>(BatchSize);

            for (int offset = 0; offset < items.Count; offset += BatchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                existingBatch.Clear();

                int end = Math.Min(offset + BatchSize, items.Count);
                for (int i = offset; i < end; i++)
                {
                    string fullPath = Path.GetFullPath(items[i].FilePath);
                    if (File.Exists(fullPath))
                    {
                        existingBatch.Add((fullPath, items[i].SizeBytes));
                    }
                    else
                    {
                        // 文件外部已被移除，视为已清理但不再重复计入空间
                        succeeded.Add(items[i].FilePath);
                    }
                }

                if (existingBatch.Count == 0)
                {
                    continue;
                }

                int batchRc = InvokeWindowsRecycleBatch(existingBatch);
                if (batchRc == 0)
                {
                    foreach (var item in existingBatch)
                    {
                        if (!File.Exists(item.FilePath))
                        {
                            succeeded.Add(item.FilePath);
                            reclaimedBytes += item.SizeBytes;
                        }
                        else
                        {
                            failed.Add((item.FilePath, "系统未能将该文件移入回收站"));
                        }
                    }
                }
                else
                {
                    // 若整批中有个别文件被占用导致批次返回非 0，自动回退为单文件重试以精确定位失败项
                    foreach (var item in existingBatch)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!File.Exists(item.FilePath))
                        {
                            succeeded.Add(item.FilePath);
                            reclaimedBytes += item.SizeBytes;
                            continue;
                        }

                        int singleRc = InvokeWindowsRecycleBatch([item]);
                        if (singleRc == 0 && !File.Exists(item.FilePath))
                        {
                            succeeded.Add(item.FilePath);
                            reclaimedBytes += item.SizeBytes;
                        }
                        else
                        {
                            failed.Add((item.FilePath, $"Windows Shell 错误码 0x{singleRc:X}"));
                        }
                    }
                }
            }

            return new RecycleOperationResult(succeeded, failed, reclaimedBytes);
        }

        // macOS / Linux FreeDesktop Trash 回退支持
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(item.FilePath))
            {
                succeeded.Add(item.FilePath);
                continue;
            }

            if (TryMoveToUnixTrash(item.FilePath, out string? error))
            {
                succeeded.Add(item.FilePath);
                reclaimedBytes += item.SizeBytes;
            }
            else
            {
                failed.Add((item.FilePath, error ?? "移入废纸篓失败"));
            }
        }

        return new RecycleOperationResult(succeeded, failed, reclaimedBytes);
    }

    private static int InvokeWindowsRecycleBatch(IReadOnlyList<(string FilePath, long SizeBytes)> batch)
    {
        // SHFileOperationW 要求每个路径以 '\0' 结尾，整个列表以额外 '\0' 双重结尾
        var sb = new StringBuilder(batch.Count * 128 + 2);
        foreach (var (filePath, _) in batch)
        {
            sb.Append(filePath);
            sb.Append('\0');
        }

        sb.Append('\0');
        string doubleNullBuffer = sb.ToString();

        IntPtr pFrom = Marshal.StringToHGlobalUni(doubleNullBuffer);
        try
        {
            ushort flags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT;

            if (IntPtr.Size == 8)
            {
                var op64 = new SHFILEOPSTRUCT64
                {
                    wFunc = FO_DELETE,
                    pFrom = pFrom,
                    fFlags = flags
                };
                return SHFileOperation64(ref op64);
            }
            else
            {
                var op32 = new SHFILEOPSTRUCT32
                {
                    wFunc = FO_DELETE,
                    pFrom = pFrom,
                    fFlags = flags
                };
                return SHFileOperation32(ref op32);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(pFrom);
        }
    }

    private static bool TryMoveToUnixTrash(string filePath, out string? error)
    {
        try
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string trashFilesDir = OperatingSystem.IsMacOS()
                ? Path.Combine(home, ".Trash")
                : Path.Combine(home, ".local", "share", "Trash", "files");

            Directory.CreateDirectory(trashFilesDir);
            string baseName = Path.GetFileNameWithoutExtension(filePath);
            string ext = Path.GetExtension(filePath);
            string destPath = Path.Combine(trashFilesDir, Path.GetFileName(filePath));
            int suffix = 1;
            while (File.Exists(destPath))
            {
                destPath = Path.Combine(trashFilesDir, $"{baseName}_{suffix++}{ext}");
            }

            File.Move(filePath, destPath);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static void RevealInFileExplorer(string filePath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Shell 接口要求 STA 线程；单独开线程，避免慢速磁盘或网络路径阻塞界面
                var thread = new Thread(() => SelectInWindowsExplorer(filePath)) { IsBackground = true };
                thread.SetApartmentState(ApartmentState.STA);
                thread.Start();
            }
            else if (OperatingSystem.IsMacOS())
            {
                Process.Start("open", ["-R", filePath]);
            }
            else
            {
                string? dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Process.Start("xdg-open", [dir]);
                }
            }
        }
        catch
        {
            // 忽略外部资源管理器启动异常
        }
    }

    // explorer.exe /select 在新开窗口时经常不选中文件，且不会复用已打开的窗口，仅作为后备
    private static void SelectInWindowsExplorer(string filePath)
    {
        try
        {
            nint pidl = ILCreateFromPathW(filePath);
            if (pidl != 0)
            {
                try
                {
                    if (SHOpenFolderAndSelectItems(pidl, 0, 0, 0) >= 0)
                    {
                        return;
                    }
                }
                finally
                {
                    ILFree(pidl);
                }
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{filePath}\"",
                UseShellExecute = true
            });
        }
        catch
        {
            // 忽略外部资源管理器启动异常
        }
    }

    public static void OpenWithDefaultApp(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return;
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = filePath,
                UseShellExecute = true
            });
        }
        catch
        {
            // 忽略外部打开异常
        }
    }
}
