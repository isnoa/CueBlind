using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using KeyShield.Agent.Settings;

namespace KeyShield.Agent.UI;

public enum OverlayTone
{
    Neutral,
    Protected,
    Warning,
}

/// <param name="Name">What the text is about, or null for a plain message.</param>
public sealed record StatusLine(string? Name, string Text, OverlayTone Tone);

/// <summary>Shows a short status in one part of the screen in use. It never takes the focus or a click.</summary>
public sealed class StatusOverlay : Window
{
    private const int ExtendedStyle = -20;
    private const int ExTransparent = 0x20;
    private const int ExToolWindow = 0x80;
    private const int ExNoActivate = 0x08000000;
    private const uint NoSize = 0x1;
    private const uint NoMove = 0x2;
    private const uint NoActivate = 0x10;
    private static readonly IntPtr InsertTopmost = new(-1);
    private const double ScreenMargin = 24;

    // Room for the shadow around the card.
    private const double ShadowMargin = 20;

    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(2.5);
    private static readonly Brush NameBrush = Frozen(0xFF, 0xB4, 0xBC, 0xC8);
    private static readonly Brush NeutralBrush = Frozen(0xFF, 0xF3, 0xF5, 0xF7);
    private static readonly Brush ProtectedBrush = Frozen(0xFF, 0x5F, 0xE0, 0x96);
    private static readonly Brush WarningBrush = Frozen(0xFF, 0xFF, 0xB8, 0x4D);

    private readonly Image _shield = new()
    {
        Width = 32,
        Height = 32,
        Margin = new Thickness(0, 0, 14, 0),
        VerticalAlignment = VerticalAlignment.Center,
    };

    private readonly Grid _lines = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        ColumnDefinitions =
        {
            new ColumnDefinition { Width = GridLength.Auto },
            new ColumnDefinition { Width = GridLength.Auto },
        },
    };

    private readonly Border _card;
    private readonly DispatcherTimer _timer;
    private OverlayPosition _position;
    private DisplayMonitor? _monitor;
    private bool _isMonitorChosen;

    public StatusOverlay()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        Title = "KeyShield 상태";
        _card = new Border
        {
            Margin = new Thickness(ShadowMargin),
            Padding = new Thickness(16, 12, 20, 12),
            Background = Frozen(0xF5, 0x1C, 0x1F, 0x25),
            BorderBrush = Frozen(0x30, 0xFF, 0xFF, 0xFF),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Direction = 270, Opacity = 0.4 },
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { _shield, _lines } },
        };
        Content = _card;
        SizeChanged += (_, _) => MoveToPosition();
        _timer = new DispatcherTimer { Interval = Duration };
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            Hide();
        };
    }

    public string Text { get; private set; } = "";

    /// <summary>
    /// Creates the window without showing it. Otherwise the first status after a start appears half a second late.
    /// </summary>
    public void Prepare() => new WindowInteropHelper(this).EnsureHandle();

    /// <param name="monitor">The monitor to use, or null for the one the user works on.</param>
    /// <param name="keep">Stays until the next call, for a result that is still to come.</param>
    /// <param name="stay">
    /// Belongs to the last status. The user may have left its window since then, and Windows then activates another
    /// one, possibly on another monitor.
    /// </param>
    public void ShowStatus(
        IReadOnlyList<StatusLine> lines,
        OverlayPosition position,
        string? monitor = null,
        bool keep = false,
        bool stay = false)
    {
        ArgumentNullException.ThrowIfNull(lines);
        _position = position;
        Text = string.Join(Environment.NewLine, lines.Select(line => line.Name is null ? line.Text : $"{line.Name}: {line.Text}"));
        _shield.Source = new DrawingImage(TrayIcon.CreateShield(GetTone(lines)));
        _lines.Children.Clear();
        _lines.RowDefinitions.Clear();
        foreach (StatusLine line in lines)
        {
            AddLine(line);
        }

        if (monitor is not null)
        {
            _monitor = DisplayMonitor.Find(monitor);
        }
        else if (_monitor is null || _isMonitorChosen || !(IsVisible || stay))
        {
            _monitor = DisplayMonitor.GetInUse();
        }

        _isMonitorChosen = monitor is not null;
        if (!IsVisible && SystemParameters.ClientAreaAnimation)
        {
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
        }

        Show();
        // Above windows that became topmost later, for example a full-screen player.
        SetWindowPos(new WindowInteropHelper(this).Handle, InsertTopmost, 0, 0, 0, 0, NoSize | NoMove | NoActivate);
        MoveToPosition();
        _timer.Stop();
        if (!keep)
        {
            _timer.Start();
        }
    }

    /// <summary>The shield has a check mark only when every line is protected.</summary>
    public static OverlayTone GetTone(IReadOnlyList<StatusLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        OverlayTone[] tones = [.. lines.Select(line => line.Tone).Distinct()];
        return tones.Length == 1 ? tones[0] : OverlayTone.Warning;
    }

    /// <summary>Top left corner for a card of this size in one part of the area.</summary>
    public static Point GetPosition(Rect area, Size size, OverlayPosition position)
    {
        double x = position switch
        {
            OverlayPosition.TopLeft or OverlayPosition.Left or OverlayPosition.BottomLeft => area.Left + ScreenMargin,
            OverlayPosition.TopRight or OverlayPosition.Right or OverlayPosition.BottomRight =>
                area.Right - size.Width - ScreenMargin,
            _ => area.Left + ((area.Width - size.Width) / 2),
        };
        double y = position switch
        {
            OverlayPosition.TopLeft or OverlayPosition.Top or OverlayPosition.TopRight => area.Top + ScreenMargin,
            OverlayPosition.BottomLeft or OverlayPosition.Bottom or OverlayPosition.BottomRight =>
                area.Bottom - size.Height - ScreenMargin,
            _ => area.Top + ((area.Height - size.Height) / 2),
        };
        return new Point(x, y);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr handle = new WindowInteropHelper(this).Handle;
        SetWindowLong(
            handle,
            ExtendedStyle,
            GetWindowLong(handle, ExtendedStyle) | ExTransparent | ExToolWindow | ExNoActivate);
    }

    private void AddLine(StatusLine line)
    {
        int row = _lines.RowDefinitions.Count;
        _lines.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var text = new TextBlock
        {
            Text = line.Text,
            Foreground = line.Tone switch
            {
                OverlayTone.Protected => ProtectedBrush,
                OverlayTone.Warning when line.Name is not null => WarningBrush,
                _ => NeutralBrush,
            },
            FontSize = 15,
            FontWeight = line.Name is null ? FontWeights.Normal : FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 360,
        };
        var margin = new Thickness(0, row == 0 ? 0 : 4, 0, 0);
        text.Margin = margin;
        Grid.SetRow(text, row);
        if (line.Name is null)
        {
            Grid.SetColumnSpan(text, 2);
        }
        else
        {
            Grid.SetColumn(text, 1);
            var name = new TextBlock
            {
                Text = line.Name,
                Foreground = NameBrush,
                FontSize = 15,
                Margin = new Thickness(margin.Left, margin.Top, 14, 0),
            };
            Grid.SetRow(name, row);
            _lines.Children.Add(name);
        }

        _lines.Children.Add(text);
    }

    private void MoveToPosition()
    {
        Point point = GetPosition(GetWorkArea(), _card.RenderSize, _position);
        Left = point.X - ShadowMargin;
        Top = point.Y - ShadowMargin;
    }

    private Rect GetWorkArea()
    {
        if (_monitor is null || PresentationSource.FromVisual(this)?.CompositionTarget is not { } target)
        {
            return SystemParameters.WorkArea;
        }

        Matrix fromPixels = target.TransformFromDevice;
        return new Rect(
            fromPixels.Transform(_monitor.WorkArea.TopLeft),
            fromPixels.Transform(_monitor.WorkArea.BottomRight));
    }

    private static SolidColorBrush Frozen(byte alpha, byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
        brush.Freeze();
        return brush;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr window, int index, int value);
}
