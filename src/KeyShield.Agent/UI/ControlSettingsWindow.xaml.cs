using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using KeyShield.Agent.Services;
using KeyShield.Agent.Settings;

namespace KeyShield.Agent.UI;

public partial class ControlSettingsWindow : Window
{
    private readonly ControlSettingsViewModel _viewModel;
    private readonly ShortcutController _shortcut;

    public ControlSettingsWindow(
        PreferencesStore preferences,
        IPolicyExecutionService policy,
        AutoStart autoStart,
        ShortcutController shortcut)
    {
        ArgumentNullException.ThrowIfNull(shortcut);
        InitializeComponent();
        Theme.Attach(this);
        _shortcut = shortcut;
        _viewModel = new ControlSettingsViewModel(preferences, policy, autoStart, shortcut.IsAvailable);
        DataContext = _viewModel;
        // The shortcut keeps working while this window is open, except while a new one is typed.
        HotkeyBox.GotKeyboardFocus += (_, _) => _shortcut.Pause();
        HotkeyBox.LostKeyboardFocus += (_, _) => _shortcut.Resume();
        Closed += (_, _) => _shortcut.Resume();
    }

    private void OnHotkeyKeyDown(object sender, KeyEventArgs e)
    {
        // Windows reports Alt combinations and keys taken by an input method separately.
        Key key = e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            _ => e.Key,
        };
        if (Keyboard.Modifiers == ModifierKeys.None && key is Key.Tab or Key.Escape)
        {
            // Leave the box or the window as usual.
            return;
        }

        e.Handled = true;
        _viewModel.ChooseHotkey(Keyboard.Modifiers, key);
    }

    private void OnClearHotkey(object sender, RoutedEventArgs e) => _viewModel.ClearHotkey();

    private void OnPositionChanged(object sender, SelectionChangedEventArgs e)
    {
        // The first selection replaces nothing: it only shows the saved value.
        if (e.RemovedItems.Count > 0
            && PositionBox.SelectedItem is PositionChoice position
            && MonitorBox.SelectedItem is MonitorChoice monitor)
        {
            _shortcut.Preview("KeyShield 상태를 여기에 표시합니다.", position.Position, monitor.Device);
        }
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (_viewModel.Save())
        {
            _shortcut.Refresh();
            _shortcut.Show("저장했습니다. KeyShield 상태를 여기에 표시합니다.", OverlayTone.Neutral);
        }
    }
}
