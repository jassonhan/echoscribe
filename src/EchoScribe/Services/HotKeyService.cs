using System.Windows;
using System.Windows.Interop;
using EchoScribe.Utils;

namespace EchoScribe.Services;

/// <summary>全局热键 Ctrl+Shift+S：切换开始/停止聆听。</summary>
public sealed class HotKeyService : IDisposable
{
    private const int HotkeyId = 0x9001;
    private HwndSource? _source;
    private IntPtr _hwnd;

    public event Action? Pressed;
    public bool IsRegistered { get; private set; }

    public bool Register(Window window)
    {
        Unregister();
        var helper = new WindowInteropHelper(window);
        _hwnd = helper.Handle;
        if (_hwnd == IntPtr.Zero) return false;

        _source = HwndSource.FromHwnd(_hwnd);
        if (_source == null) return false;

        _source.AddHook(WndProc);
        IsRegistered = Win32.RegisterHotKey(
            _hwnd, HotkeyId,
            Win32.MOD_CONTROL | Win32.MOD_SHIFT | Win32.MOD_NOREPEAT,
            Win32.VK_S);
        return IsRegistered;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            Pressed?.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Unregister()
    {
        if (_hwnd != IntPtr.Zero && IsRegistered)
            Win32.UnregisterHotKey(_hwnd, HotkeyId);
        try { _source?.RemoveHook(WndProc); } catch { }
        _source = null;
        _hwnd = IntPtr.Zero;
        IsRegistered = false;
    }

    public void Dispose() => Unregister();
}
