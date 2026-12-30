using System;
using System.Runtime.InteropServices;

namespace TwinPix.Services;

/// <summary>
/// Windows 任务栏图标进度条服务（直接调用 ITaskbarList3 COM vtable，零反射兼容 NativeAOT）。
/// </summary>
public sealed unsafe partial class TaskbarProgressService : IDisposable
{
    private const uint CLSCTX_INPROC_SERVER = 0x1;

    private const uint TBPF_NOPROGRESS = 0x0;
    private const uint TBPF_INDETERMINATE = 0x1;
    private const uint TBPF_NORMAL = 0x2;

    // IUnknown(0..2) -> ITaskbarList(3..7) -> ITaskbarList2(8) -> ITaskbarList3(9..)
    private const int VTableSlotRelease = 2;
    private const int VTableSlotHrInit = 3;
    private const int VTableSlotSetProgressValue = 9;
    private const int VTableSlotSetProgressState = 10;

    private static readonly Guid ClsidTaskbarList = new("56FDF344-FD6D-11D0-958A-006097C9A090");
    private static readonly Guid IidTaskbarList3 = new("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF");

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        in Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out nint ppv);

    private nint _taskbarList;
    private bool _initAttempted;
    private bool _disposed;
    private nint _lastHwnd;
    private uint _lastState = TBPF_NOPROGRESS;
    private ulong _lastCompleted;
    private ulong _lastTotal;

    public void SetIndeterminate(nint hwnd)
    {
        if (!OperatingSystem.IsWindows() || _disposed || hwnd == 0)
        {
            return;
        }

        if (_lastHwnd == hwnd && _lastState == TBPF_INDETERMINATE)
        {
            return;
        }

        if (!EnsureInitialized())
        {
            return;
        }

        SetProgressStateNative(hwnd, TBPF_INDETERMINATE);
        _lastHwnd = hwnd;
        _lastState = TBPF_INDETERMINATE;
    }

    public void SetValue(nint hwnd, ulong completed, ulong total)
    {
        if (!OperatingSystem.IsWindows() || _disposed || hwnd == 0 || total == 0)
        {
            return;
        }

        if (completed > total)
        {
            completed = total;
        }

        if (_lastHwnd == hwnd
            && _lastState == TBPF_NORMAL
            && _lastCompleted == completed
            && _lastTotal == total)
        {
            return;
        }

        if (!EnsureInitialized())
        {
            return;
        }

        if (_lastHwnd != hwnd || _lastState != TBPF_NORMAL)
        {
            SetProgressStateNative(hwnd, TBPF_NORMAL);
        }

        SetProgressValueNative(hwnd, completed, total);
        _lastHwnd = hwnd;
        _lastState = TBPF_NORMAL;
        _lastCompleted = completed;
        _lastTotal = total;
    }

    public void Clear(nint hwnd)
    {
        if (!OperatingSystem.IsWindows() || _disposed || hwnd == 0)
        {
            return;
        }

        if (_lastHwnd == hwnd && _lastState == TBPF_NOPROGRESS)
        {
            return;
        }

        if (_taskbarList == 0)
        {
            _lastHwnd = hwnd;
            _lastState = TBPF_NOPROGRESS;
            return;
        }

        SetProgressStateNative(hwnd, TBPF_NOPROGRESS);
        _lastHwnd = hwnd;
        _lastState = TBPF_NOPROGRESS;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_taskbarList != 0)
        {
            if (_lastHwnd != 0 && _lastState != TBPF_NOPROGRESS)
            {
                SetProgressStateNative(_lastHwnd, TBPF_NOPROGRESS);
            }

            nint ptr = _taskbarList;
            _taskbarList = 0;
            ReleaseNative(ptr);
        }
    }

    private bool EnsureInitialized()
    {
        if (_taskbarList != 0)
        {
            return true;
        }

        if (_initAttempted)
        {
            return false;
        }

        _initAttempted = true;

        if (CoCreateInstance(ClsidTaskbarList, 0, CLSCTX_INPROC_SERVER, IidTaskbarList3, out nint instance) < 0
            || instance == 0)
        {
            return false;
        }

        if (HrInitNative(instance) < 0)
        {
            ReleaseNative(instance);
            return false;
        }

        _taskbarList = instance;
        return true;
    }

    private static nint GetVTableSlot(nint comObject, int slotIndex)
    {
        nint* vtable = *(nint**)comObject;
        return vtable[slotIndex];
    }

    private static int HrInitNative(nint comObject)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, int>)GetVTableSlot(comObject, VTableSlotHrInit);
        return fn(comObject);
    }

    private static void ReleaseNative(nint comObject)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, uint>)GetVTableSlot(comObject, VTableSlotRelease);
        _ = fn(comObject);
    }

    private void SetProgressStateNative(nint hwnd, uint flags)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, nint, uint, int>)GetVTableSlot(_taskbarList, VTableSlotSetProgressState);
        _ = fn(_taskbarList, hwnd, flags);
    }

    private void SetProgressValueNative(nint hwnd, ulong completed, ulong total)
    {
        var fn = (delegate* unmanaged[Stdcall]<nint, nint, ulong, ulong, int>)GetVTableSlot(_taskbarList, VTableSlotSetProgressValue);
        _ = fn(_taskbarList, hwnd, completed, total);
    }
}
