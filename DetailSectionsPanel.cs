using System.Windows;
using System.Windows.Controls;

namespace GameHub;

public sealed class DetailSectionsPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize) =>
        LayoutSections(double.IsFinite(availableSize.Width) ? availableSize.Width : 960, measure: true);

    protected override Size ArrangeOverride(Size finalSize)
    {
        LayoutSections(finalSize.Width, measure: false);
        return finalSize;
    }

    private Size LayoutSections(double width, bool measure)
    {
        const double gap = 12;
        var columns = Math.Clamp((int)((width + gap) / (340 + gap)), 1, 3);
        var columnWidth = (width - (columns - 1) * gap) / columns;
        var top = 0d;

        for (var start = 0; start < InternalChildren.Count;)
        {
            var fullWidth = IsLongSection(InternalChildren[start]);
            var end = start + 1;
            while (!fullWidth && end - start < columns && end < InternalChildren.Count &&
                   !IsLongSection(InternalChildren[end]))
                end++;

            var cardWidth = fullWidth ? width : columnWidth;
            var rowHeight = 0d;
            for (var index = start; index < end; index++)
            {
                var card = InternalChildren[index];
                if (measure)
                    card.Measure(new Size(cardWidth, double.PositiveInfinity));
                rowHeight = Math.Max(rowHeight, card.DesiredSize.Height);
            }

            if (!measure)
            {
                for (var index = start; index < end; index++)
                    InternalChildren[index].Arrange(new Rect((index - start) * (columnWidth + gap), top,
                        cardWidth, rowHeight));
            }

            top += rowHeight + gap;
            start = end;
        }

        return new Size(width, Math.Max(0, top - gap));
    }

    private static bool IsLongSection(UIElement child) =>
        child is ContentPresenter { Content: StoreSection section } &&
        (section.Text.Length >= 300 || section.Title.StartsWith("Sobre o jogo", StringComparison.Ordinal));
}
