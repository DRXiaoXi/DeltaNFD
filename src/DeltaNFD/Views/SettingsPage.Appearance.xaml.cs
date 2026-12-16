using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace DeltaNFD.Views;

/// <summary>A named preset. Only the check and its accessible description change; controls keep keyboard focus.</summary>
public sealed class AccentOption(string name, byte r, byte g, byte b) : INotifyPropertyChanged
{
    public string Name { get; } = name;
    public Color Color { get; } = Color.FromArgb(255, r, g, b);
    public string Hex { get; } = $"#{r:X2}{g:X2}{b:X2}";
    public SolidColorBrush SwatchBrush { get; } = new(Color.FromArgb(255, r, g, b));
    private bool _selected;
    public string AccessibleName => $"{Name}，{Hex}，{SelectionStatus}";
    public string SelectionStatus => _selected ? "已选中" : "未选中";
    public Visibility CheckVisibility => _selected ? Visibility.Visible : Visibility.Collapsed;
    public event PropertyChangedEventHandler? PropertyChanged;
    internal void Mark(bool selected)
    {
        if (_selected == selected) return;
        _selected = selected;
        PropertyChanged?.Invoke(this, new(nameof(CheckVisibility)));
        PropertyChanged?.Invoke(this, new(nameof(SelectionStatus)));
        PropertyChanged?.Invoke(this, new(nameof(AccessibleName)));
    }
}

/// <summary>Visual editor only. It never reads/saves preferences, opens files, or changes Windows settings.</summary>
public sealed partial class SettingsAppearanceEditor : UserControl
{
    // These are the existing saved choices, not foreground colors. Text/checks use semantic brushes.
    private readonly AccentOption[] _presets =
    [
        new("天空蓝", 0x5E, 0xB0, 0xFF), new("军事橙", 0xF9, 0x73, 0x16),
        new("薄荷绿", 0x0F, 0xF7, 0x96), new("紫罗兰", 0xA7, 0x8B, 0xFA),
        new("玫粉", 0xF4, 0x72, 0xB6), new("琥珀", 0xFB, 0xBF, 0x24),
        new("青碧", 0x22, 0xD3, 0xEE), new("石墨", 0x94, 0xA3, 0xB8),
    ];
    private bool _hasSnapshot, _showingSnapshot;
    private int _themeIndex, _materialIndex;
    private bool _imageEnabled;
    private double _dimPercent;
    private string _accentHex = "", _accentName = "";

    public event Action<int>? ThemeIndexRequested;
    public event Action<int>? MaterialIndexRequested;
    public event Action<Color>? AccentRequested;
    public event Action<bool>? ImageEnabledRequested;
    public event Action<double>? DimRequested;
    public event Action? ChooseAccentRequested;
    public event Action? ChooseImageRequested;
    public event Action? ResetImageRequested;

    public SettingsAppearanceEditor()
    {
        InitializeComponent();
        AccentSwatchList.ItemsSource = _presets;
        ActualThemeChanged += (_, _) => RefreshPreviewLabel();
    }

    // Also used for initial load, system theme/transparency changes and programmatic refreshes.
    // None of these passes represents user intent (including slider coercion and selector creation).
    public void ShowAppearance(int themeIndex, int materialIndex, Color accent, bool imageEnabled,
        double dimOpacity, string imageDescription, string materialDescription)
    {
        _showingSnapshot = true;
        try
        {
            _themeIndex = themeIndex is >= 0 and <= 2 ? themeIndex : 2;
            _materialIndex = materialIndex is >= 0 and <= 2 ? materialIndex : 0;
            _imageEnabled = imageEnabled;
            _dimPercent = 100 * (double.IsFinite(dimOpacity) ? Math.Clamp(dimOpacity, 0, 1) : 0.55);
            _accentHex = $"#{accent.R:X2}{accent.G:X2}{accent.B:X2}";
            var selected = _presets.FirstOrDefault(option => option.Hex == _accentHex);
            _accentName = selected?.Name ?? "自定义色";
            foreach (var option in _presets) option.Mark(ReferenceEquals(option, selected));
            AppearanceThemePicker.SelectedIndex = _themeIndex;
            AppearanceMaterialPicker.SelectedIndex = _materialIndex;
            WallpaperToggle.IsOn = imageEnabled;
            ChooseImageButton.IsEnabled = ResetImageButton.IsEnabled = DimSlider.IsEnabled = imageEnabled;
            DimSlider.Value = _dimPercent;
            DimPercentText.Text = $"{_dimPercent:0.#}%";
            CustomAccentButton.Content = selected is null ? "自定义颜色…（已选）" : "自定义颜色…";
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(CustomAccentButton, selected is null ? "已选中" : "未选中");
            CurrentAccentText.Text = $"已选：{_accentName} · {_accentHex}";
            BackgroundStatusText.Text = imageDescription;
            EffectiveMaterialText.Text = string.IsNullOrWhiteSpace(materialDescription) ? "正在读取窗口材质…" : "当前效果：" + materialDescription;
            MaterialHint.Text = _materialIndex switch
            {
                1 => "将窗口还原并叠在有颜色的窗口上。当前效果为「窗后磨砂」时，切到别的窗口也会保留侧栏磨砂；输入框和选中项仍是实色。",
                2 => "窗口不透出桌面。想看窗后磨砂，请选择「通透玻璃」。",
                _ => "默认优先使用窗后磨砂；设备只支持云母时取桌面壁纸色。两者都不可用时使用实色。",
            };
            _hasSnapshot = true;
            RefreshPreviewLabel();
        }
        finally { _showingSnapshot = false; }
    }

    internal void ShowNotice(string message)
    {
        AppearanceMessage.Text = message;
        AppearanceMessage.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private bool AcceptsEdits => _hasSnapshot && !_showingSnapshot;

    private void RefreshPreviewLabel()
    {
        if (!_hasSnapshot) return;
        var actual = ActualTheme == ElementTheme.Dark ? "深色" : "浅色";
        PreviewThemeText.Text = (_themeIndex == 2 ? $"跟随系统（{actual}）" : actual) + " · " + _accentName;
    }

    private void Theme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AcceptsEdits && AppearanceThemePicker.SelectedIndex is >= 0 and <= 2 && AppearanceThemePicker.SelectedIndex != _themeIndex)
            ThemeIndexRequested?.Invoke(AppearanceThemePicker.SelectedIndex);
    }

    private void Material_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AcceptsEdits && AppearanceMaterialPicker.SelectedIndex is >= 0 and <= 2 && AppearanceMaterialPicker.SelectedIndex != _materialIndex)
            MaterialIndexRequested?.Invoke(AppearanceMaterialPicker.SelectedIndex);
    }

    private void AccentSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (AcceptsEdits && sender is Button { Tag: string hex } && hex != _accentHex && _presets.FirstOrDefault(p => p.Hex == hex) is { } preset)
            AccentRequested?.Invoke(preset.Color);
    }

    private void Wallpaper_Toggled(object sender, RoutedEventArgs e)
    {
        if (AcceptsEdits && WallpaperToggle.IsOn != _imageEnabled) ImageEnabledRequested?.Invoke(WallpaperToggle.IsOn);
    }

    private void Dim_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (AcceptsEdits && _imageEnabled && Math.Abs(e.NewValue - _dimPercent) > 0.001)
            DimRequested?.Invoke(e.NewValue / 100);
    }

    private void CustomAccent_Click(object sender, RoutedEventArgs e) { if (AcceptsEdits) ChooseAccentRequested?.Invoke(); }
    private void ChooseImage_Click(object sender, RoutedEventArgs e) { if (AcceptsEdits && _imageEnabled) ChooseImageRequested?.Invoke(); }
    private void ResetImage_Click(object sender, RoutedEventArgs e) { if (AcceptsEdits && _imageEnabled) ResetImageRequested?.Invoke(); }
}
