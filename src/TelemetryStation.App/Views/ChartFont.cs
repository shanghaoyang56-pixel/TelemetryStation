using System.Windows.Media;

namespace TelemetryStation.App.Views;

/// <summary>图表字体。ScottPlot 默认字体没有中文字形，标题会显示成方块；自动检测又可能选中繁体字体，所以优先用微软雅黑。</summary>
public static class ChartFont
{
    private const string Preferred = "Microsoft YaHei";

    public static string Name { get; } =
        Fonts.SystemFontFamilies.Any(f => f.Source == Preferred || f.FamilyNames.Values.Contains(Preferred))
            ? Preferred
            : ScottPlot.Fonts.Detect("电池");
}
