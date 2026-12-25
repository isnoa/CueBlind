using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace KeyShield.Agent.UI;

public enum ThemeKind
{
    Light,
    Dark,
    HighContrast,
}

/// <summary>The colors of the windows, the same as in the popup. The shapes are in Theme.xaml.</summary>
public static class Theme
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const int UseImmersiveDarkMode = 20;

    // Light, dark. Green is only for confirmed protection.
    private static readonly Dictionary<string, (uint Light, uint Dark)> Colors = new()
    {
        ["Page"] = (0xF3F4F6, 0x1C1F23),
        ["Card"] = (0xFFFFFF, 0x282C32),
        ["Text"] = (0x1B1F24, 0xECEEF1),
        ["Muted"] = (0x59616B, 0xAAB1BB),
        ["Line"] = (0xDFE2E7, 0x3D434B),
        ["Edge"] = (0x818A95, 0x7B848F),
        ["Field"] = (0xFFFFFF, 0x1F2227),
        ["Hover"] = (0xF0F2F5, 0x333840),
        ["Soft"] = (0xE6E8EC, 0x383D45),
        ["Accent"] = (0x1A5FD0, 0x2F6FDB),
        ["AccentHover"] = (0x164FAE, 0x4580E4),
        ["OnAccent"] = (0xFFFFFF, 0xFFFFFF),
        ["Focus"] = (0x1A5FD0, 0x8AB4FF),
        ["Ok"] = (0x17693C, 0x7DDBA3),
        ["OkSoft"] = (0xDCF2E4, 0x1D3D2B),
        ["Warn"] = (0x8A4B00, 0xF5BD6B),
        ["WarnSoft"] = (0xFDECCF, 0x45331A),
    };

    /// <summary>Follows the Windows setting, also when it changes while the window exists.</summary>
    public static void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        Apply(window, GetCurrent());
        window.SourceInitialized += (_, _) => Apply(window, GetCurrent());
        window.Activated += (_, _) => Apply(window, GetCurrent());
    }

    public static void Apply(Window window, ThemeKind kind)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.Resources["ThemeKind"] is not ThemeKind applied || applied != kind || kind == ThemeKind.HighContrast)
        {
            window.Resources["ThemeKind"] = kind;
            foreach ((string name, (uint light, uint dark)) in Colors)
            {
                var brush = new SolidColorBrush(kind switch
                {
                    ThemeKind.HighContrast => GetSystemColor(name),
                    ThemeKind.Dark => ToColor(dark),
                    _ => ToColor(light),
                });
                brush.Freeze();
                window.Resources[name] = brush;
            }
        }

        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero)
        {
            // Only the look of the title bar: an older Windows that refuses it changes nothing.
            int isDark = kind == ThemeKind.Dark ? 1 : 0;
            _ = DwmSetWindowAttribute(handle, UseImmersiveDarkMode, ref isDark, sizeof(int));
        }
    }

    private static ThemeKind GetCurrent()
    {
        if (SystemParameters.HighContrast)
        {
            return ThemeKind.HighContrast;
        }

        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
        return key?.GetValue("AppsUseLightTheme") is 0 ? ThemeKind.Dark : ThemeKind.Light;
    }

    private static Color GetSystemColor(string name) => name switch
    {
        "Accent" or "AccentHover" or "Focus" => SystemColors.HighlightColor,
        "OnAccent" => SystemColors.HighlightTextColor,
        "Page" or "Card" or "Field" or "Hover" or "Soft" or "OkSoft" or "WarnSoft" => SystemColors.WindowColor,
        _ => SystemColors.WindowTextColor,
    };

    private static Color ToColor(uint rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
