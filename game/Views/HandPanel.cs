using System.Windows;
using System.Windows.Controls;

namespace Guandan.Views;

public sealed class HandPanel : Panel
{
    private const double CardWidth = 73;
    private const double CardHeight = 106;
    private const double MaxStep = 59;
    private const double TopSpace = 17;

    protected override Size MeasureOverride(Size availableSize)
    {
        var visible = 0;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(CardWidth, CardHeight));
            if (OccupiesSlot(child)) visible++;
        }
        var preferred = visible == 0 ? 0 : CardWidth + (visible - 1) * MaxStep;
        return new Size(Math.Min(preferred, availableSize.Width), CardHeight + TopSpace);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var count = InternalChildren.Count;
        if (count == 0) return finalSize;
        var visible = 0;
        for (var i = 0; i < count; i++) if (OccupiesSlot(InternalChildren[i])) visible++;
        var step = visible < 2 ? 0 : Math.Clamp((finalSize.Width - CardWidth) / (visible - 1), 0, MaxStep);
        var left = Math.Max(0, (finalSize.Width - (visible == 0 ? 0 : CardWidth + (visible - 1) * step)) / 2);
        var placed = 0;
        for (var i = 0; i < count; i++)
        {
            var child = InternalChildren[i];
            if (!OccupiesSlot(child))
            {
                child.Arrange(new Rect(0, 0, 0, 0));
                continue;
            }
            child.Arrange(new Rect(left + placed * step, TopSpace, CardWidth, CardHeight));
            placed++;
        }
        return finalSize;
    }

    private static bool OccupiesSlot(UIElement child) =>
        child.Visibility == Visibility.Visible &&
        child is not FrameworkElement { DataContext: ViewModels.CardTileModel { IsRevealed: false } };
}
