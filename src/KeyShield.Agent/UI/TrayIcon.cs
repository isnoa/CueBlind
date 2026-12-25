using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace KeyShield.Agent.UI;

/// <summary>One icon next to the Windows clock. Use it on the UI thread.</summary>
public sealed class TrayIcon : IDisposable
{
    private const uint IconId = 1;
    private const int CallbackMessage = 0x8000 + 1;
    private const int IconSize = 32;
    private const int MaxTooltipLength = 127;

    private const uint AddIcon = 0;
    private const uint ModifyIcon = 1;
    private const uint DeleteIcon = 2;
    private const uint SetVersion = 4;
    private const uint HasMessage = 0x1;
    private const uint HasIcon = 0x2;
    private const uint HasTooltip = 0x4;
    private const uint HasNotice = 0x10;
    private const uint ShowTooltip = 0x80;
    private const uint Version4 = 4;

    private const int ContextMenuEvent = 0x007B;
    private const int SelectEvent = 0x0400;
    private const int KeySelectEvent = 0x0401;
    private const int NoticeSelectEvent = 0x0405;

    // Windows sends this when the taskbar was restarted and has lost every icon.
    private static readonly int TaskbarCreated = (int)RegisterWindowMessage("TaskbarCreated");

    // Only a top-level window receives that message, so this one is hidden instead of message-only.
    private readonly HwndSource _window;
    private OverlayTone _tone;
    private string _tooltip = "KeyShield";
    private IntPtr _icon;

    public TrayIcon()
    {
        _window = new HwndSource(new HwndSourceParameters("KeyShield.Tray") { WindowStyle = 0 });
        _window.AddHook(OnMessage);
        _icon = CreateIcon(_tone);
    }

    public event Action? Selected;

    public event Action? MenuRequested;

    /// <summary>False when Windows did not accept the icon, so that the user cannot reach it.</summary>
    public bool IsVisible { get; private set; }

    public bool TryShow()
    {
        NotifyIconData data = CreateData();
        IsVisible = ShellNotifyIcon(AddIcon, ref data);
        if (IsVisible)
        {
            data.Version = Version4;
            ShellNotifyIcon(SetVersion, ref data);
        }

        return IsVisible;
    }

    public void Set(OverlayTone tone, string tooltip)
    {
        ArgumentNullException.ThrowIfNull(tooltip);
        _tooltip = tooltip.Length > MaxTooltipLength ? tooltip[..MaxTooltipLength] : tooltip;
        IntPtr replaced = IntPtr.Zero;
        if (tone != _tone)
        {
            _tone = tone;
            replaced = _icon;
            _icon = CreateIcon(tone);
        }

        if (IsVisible)
        {
            NotifyIconData data = CreateData();
            ShellNotifyIcon(ModifyIcon, ref data);
        }

        if (replaced != IntPtr.Zero)
        {
            DestroyIcon(replaced);
        }
    }

    /// <summary>Shows a notification of Windows. Selecting it is the same as selecting the icon.</summary>
    public void Notify(string title, string text)
    {
        if (IsVisible)
        {
            NotifyIconData data = CreateData();
            data.Flags |= HasNotice;
            data.InfoTitle = title;
            data.Info = text;
            ShellNotifyIcon(ModifyIcon, ref data);
        }
    }

    public void Dispose()
    {
        if (IsVisible)
        {
            NotifyIconData data = CreateData();
            ShellNotifyIcon(DeleteIcon, ref data);
            IsVisible = false;
        }

        _window.Dispose();
        if (_icon != IntPtr.Zero)
        {
            DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }
    }

    /// <summary>A shield with a check mark or an exclamation mark, so that color is not the only difference.</summary>
    public static Drawing CreateShield(OverlayTone tone)
    {
        Color color = tone switch
        {
            OverlayTone.Protected => Color.FromRgb(0x1F, 0x8A, 0x4F),
            OverlayTone.Warning => Color.FromRgb(0xC7, 0x6A, 0x00),
            _ => Color.FromRgb(0x6B, 0x74, 0x80),
        };
        var shield = new DrawingGroup();
        using (DrawingContext context = shield.Open())
        {
            // The white edge keeps it visible on a dark and on a light taskbar.
            context.DrawGeometry(
                new SolidColorBrush(color),
                new Pen(Brushes.White, 2),
                Geometry.Parse("M16,2 L28,6 V15 C28,23 23,28 16,30 C9,28 4,23 4,15 V6 Z"));
            string? sign = tone switch
            {
                OverlayTone.Protected => "M10,16 L14.5,20.5 L22,11.5",
                OverlayTone.Warning => "M16,8.5 V17.5 M16,20.5 V24",
                _ => null,
            };
            if (sign is not null)
            {
                context.DrawGeometry(null, new Pen(Brushes.White, 3.5), Geometry.Parse(sign));
            }
        }

        shield.Freeze();
        return shield;
    }

    public static BitmapSource Draw(OverlayTone tone)
    {
        var visual = new DrawingVisual();
        using (DrawingContext context = visual.RenderOpen())
        {
            context.DrawDrawing(CreateShield(tone));
        }

        var bitmap = new RenderTargetBitmap(IconSize, IconSize, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        return bitmap;
    }

    private static IntPtr CreateIcon(OverlayTone tone)
    {
        // Windows accepts an icon image in PNG format.
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(Draw(tone)));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        byte[] png = stream.ToArray();
        return CreateIconFromResourceEx(png, (uint)png.Length, true, 0x00030000, IconSize, IconSize, 0);
    }

    private NotifyIconData CreateData() => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        Window = _window.Handle,
        Id = IconId,
        Flags = HasMessage | HasIcon | HasTooltip | ShowTooltip,
        CallbackMessage = CallbackMessage,
        Icon = _icon,
        Tooltip = _tooltip,
    };

    private IntPtr OnMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == TaskbarCreated)
        {
            TryShow();
        }
        else if (message == CallbackMessage)
        {
            handled = true;
            switch ((int)(lParam.ToInt64() & 0xFFFF))
            {
                case SelectEvent or KeySelectEvent or NoticeSelectEvent:
                    Selected?.Invoke();
                    break;
                case ContextMenuEvent:
                    MenuRequested?.Invoke();
                    break;
            }
        }

        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr Icon;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Tooltip;

        public uint State;
        public uint StateMask;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string? Info;

        public uint Version;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string? InfoTitle;

        public uint InfoFlags;
        public Guid Item;
        public IntPtr BalloonIcon;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconFromResourceEx(
        byte[] bits,
        uint size,
        [MarshalAs(UnmanagedType.Bool)] bool isIcon,
        uint version,
        int width,
        int height,
        uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);
}
