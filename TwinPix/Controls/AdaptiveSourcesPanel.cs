using System;
using Avalonia;
using Avalonia.Controls;

namespace TwinPix.Controls;

/// <summary>
/// 自适应单行切换容器：当第 0 个子元素（内联标签条）在当前可用宽度内能完整放下时显示完整标签条；
/// 一旦单行放不下（或超出阈值 ForceOverview），自动切换显示第 1 个子元素（概览胶囊）。
/// </summary>
public sealed class AdaptiveSourcesPanel : Panel
{
    public static readonly StyledProperty<bool> ForceOverviewProperty =
        AvaloniaProperty.Register<AdaptiveSourcesPanel, bool>(nameof(ForceOverview));

    static AdaptiveSourcesPanel()
    {
        ClipToBoundsProperty.OverrideDefaultValue<AdaptiveSourcesPanel>(true);
        AffectsMeasure<AdaptiveSourcesPanel>(ForceOverviewProperty);
        AffectsArrange<AdaptiveSourcesPanel>(ForceOverviewProperty);
    }

    public bool ForceOverview
    {
        get => GetValue(ForceOverviewProperty);
        set => SetValue(ForceOverviewProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count < 2)
        {
            return base.MeasureOverride(availableSize);
        }

        Control inlineChild = Children[0];
        Control overviewChild = Children[1];

        // 始终测量概览胶囊（单个轻量控件，开销可忽略），确保在 ArrangeOverride 中尺寸始终就绪
        overviewChild.Measure(availableSize);

        if (ForceOverview)
        {
            return overviewChild.DesiredSize;
        }

        inlineChild.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        double requiredInlineWidth = inlineChild.DesiredSize.Width;

        return requiredInlineWidth <= availableSize.Width
            ? new Size(requiredInlineWidth, inlineChild.DesiredSize.Height)
            : overviewChild.DesiredSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count < 2)
        {
            return base.ArrangeOverride(finalSize);
        }

        Control inlineChild = Children[0];
        Control overviewChild = Children[1];

        bool showOverview = ForceOverview || inlineChild.DesiredSize.Width > finalSize.Width + 0.5;

        if (showOverview)
        {
            SetChildActiveState(inlineChild, active: false);
            SetChildActiveState(overviewChild, active: true);

            inlineChild.Arrange(new Rect(-10000, -10000, 0, 0));

            double w = Math.Min(finalSize.Width, overviewChild.DesiredSize.Width);
            double h = overviewChild.DesiredSize.Height;
            double y = Math.Max(0, (finalSize.Height - h) * 0.5);
            overviewChild.Arrange(new Rect(0, y, w, h));
        }
        else
        {
            SetChildActiveState(inlineChild, active: true);
            SetChildActiveState(overviewChild, active: false);

            overviewChild.Arrange(new Rect(-10000, -10000, 0, 0));

            double w = Math.Min(finalSize.Width, inlineChild.DesiredSize.Width);
            double h = inlineChild.DesiredSize.Height;
            double y = Math.Max(0, (finalSize.Height - h) * 0.5);
            inlineChild.Arrange(new Rect(0, y, w, h));
        }

        return finalSize;
    }

    private static void SetChildActiveState(Control control, bool active)
    {
        control.Opacity = active ? 1.0 : 0.0;
        control.IsHitTestVisible = active;
    }
}
