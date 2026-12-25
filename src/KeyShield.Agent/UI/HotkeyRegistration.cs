using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using KeyShield.Agent.Settings;

namespace KeyShield.Agent.UI;

/// <summary>
/// Holds one system-wide shortcut. Windows reports only this shortcut; no other key is ever seen here.
/// Use it on the UI thread.
/// </summary>
public sealed class HotkeyRegistration : IDisposable
{
    private const int HotkeyId = 1;
    private const int WmHotkey = 0x0312;
    private const uint ModNoRepeat = 0x4000;
    private static readonly IntPtr MessageOnlyWindow = new(-3);

    private HwndSource? _window;
    private bool _registered;

    public event Action? Pressed;

    /// <summary>Replaces the shortcut; null only removes it. Returns false when another program uses it.</summary>
    public bool TrySet(Hotkey? hotkey)
    {
        if (_window is null)
        {
            _window = new HwndSource(new HwndSourceParameters("KeyShield.Hotkey")
            {
                ParentWindow = MessageOnlyWindow,
                WindowStyle = 0,
            });
            _window.AddHook(OnMessage);
        }

        if (_registered)
        {
            UnregisterHotKey(_window.Handle, HotkeyId);
            _registered = false;
        }

        // The modifier values of WPF are the ones Windows uses.
        _registered = hotkey is { IsAllowed: true }
            && RegisterHotKey(
                _window.Handle,
                HotkeyId,
                (uint)hotkey.Modifier | ModNoRepeat,
                (uint)KeyInterop.VirtualKeyFromKey(hotkey.Key));
        return hotkey is null || _registered;
    }

    public void Dispose()
    {
        if (_window is not null)
        {
            TrySet(null);
            _window.Dispose();
            _window = null;
        }
    }

    private IntPtr OnMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmHotkey && wParam == HotkeyId)
        {
            handled = true;
            Pressed?.Invoke();
        }

        return IntPtr.Zero;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint virtualKey);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr window, int id);
}
