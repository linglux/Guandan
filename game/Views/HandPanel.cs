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
        foreach (UIElement child in InternalChildren) child.Measure(new Size(CardWidth, CardHeight));
        var preferred = InternalChildren.Count == 0 ? 0 : CardWidth + (InternalChildren.Count - 1) * MaxStep;
        return new Size(Math.Min(preferred, availableSize.Width), CardHeight + TopSpace);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var count = InternalChildren.Count;
        if (count == 0) return finalSize;
        var step = count < 2 ? 0 : Math.Clamp((finalSize.Width - CardWidth) / (count - 1), 0, MaxStep);
        var left = Math.Max(0, (finalSize.Width - CardWidth - (count - 1) * step) / 2);
        for (var i = 0; i < count; i++) InternalChildren[i].Arrange(new Rect(left + i * step, TopSpace, CardWidth, CardHeight));
        return finalSize;
    }
}
