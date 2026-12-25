using System.Windows;

namespace KeyShield.Agent.UI;

public partial class ObsSettingsWindow : Window
{
    private readonly ObsSettingsViewModel _viewModel;

    public ObsSettingsWindow(ObsSettingsViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        Theme.Attach(this);
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.PropertyChanged += (_, _) => ShowStoredPasswordMark();
        ShowStoredPasswordMark();
        Loaded += OnLoaded;
    }

    private void OnPasswordInputChanged(object sender, RoutedEventArgs e) => ShowStoredPasswordMark();

    /// <summary>Gives way as soon as the user goes to the box to type another password.</summary>
    private void ShowStoredPasswordMark()
    {
        StoredPasswordMark.Visibility = _viewModel.HasStoredPassword
            && PasswordInput.Password.Length == 0
            && !PasswordInput.IsKeyboardFocused
                ? Visibility.Visible
                : Visibility.Collapsed;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        await _viewModel.ShowSavedAsync();
    }

    private async void OnLoadScenes(object sender, RoutedEventArgs e)
    {
        await _viewModel.LoadScenesAsync(PasswordInput.Password);
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        await _viewModel.SaveAsync(PasswordInput.Password);
    }

    private async void OnRemove(object sender, RoutedEventArgs e)
    {
        MessageBoxResult answer = MessageBox.Show(
            this,
            "OBS 설정과 저장된 비밀번호를 지울까요? 다시 쓰려면 새로 입력해야 합니다.",
            "KeyShield",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes)
        {
            await _viewModel.RemoveAsync();
            PasswordInput.Clear();
        }
    }
}
