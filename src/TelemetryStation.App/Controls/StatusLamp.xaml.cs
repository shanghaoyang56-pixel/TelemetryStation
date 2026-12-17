using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TelemetryStation.App.Controls;

/// <summary>
/// 状态指示灯：IsOn 为 true 时显示 OnBrush（默认绿色），否则显示灰色。
/// 告警类的灯把 OnBrush 设成红色即可。
/// </summary>
public partial class StatusLamp : UserControl
{
    private static readonly Brush OffBrush = new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC));

    public static readonly DependencyProperty IsOnProperty = DependencyProperty.Register(
        nameof(IsOn), typeof(bool), typeof(StatusLamp), new PropertyMetadata(false, OnVisualChanged));

    public static readonly DependencyProperty OnBrushProperty = DependencyProperty.Register(
        nameof(OnBrush), typeof(Brush), typeof(StatusLamp),
        new PropertyMetadata(new SolidColorBrush(Color.FromRgb(0x2E, 0xB8, 0x4B)), OnVisualChanged));

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(StatusLamp), new PropertyMetadata(string.Empty));

    static StatusLamp()
    {
        OffBrush.Freeze();
    }

    public StatusLamp()
    {
        InitializeComponent();
        UpdateLamp();
    }

    public bool IsOn
    {
        get => (bool)GetValue(IsOnProperty);
        set => SetValue(IsOnProperty, value);
    }

    public Brush OnBrush
    {
        get => (Brush)GetValue(OnBrushProperty);
        set => SetValue(OnBrushProperty, value);
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    private static void OnVisualChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((StatusLamp)d).UpdateLamp();

    private void UpdateLamp() => Lamp.Fill = IsOn ? OnBrush : OffBrush;
}
