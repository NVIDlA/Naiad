using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Tideway.Core.Models;
using Tideway.Core.Services;
using Windows.UI;

namespace Tideway.App.Controls;

public sealed partial class StackedTrafficBarChart : UserControl
{
    private IReadOnlyList<TimeSeriesTrafficPoint> _points = [];
    private bool _groupByDay;

    public StackedTrafficBarChart()
    {
        InitializeComponent();
    }

    public void UpdateData(IReadOnlyList<TimeSeriesTrafficPoint> points, bool groupByDay)
    {
        _points = points;
        _groupByDay = groupByDay;
        Redraw();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => Redraw();

    private void Redraw()
    {
        BarsHost.Children.Clear();
        BarsHost.ColumnDefinitions.Clear();
        AxisHost.Children.Clear();
        AxisHost.ColumnDefinitions.Clear();

        if (_points.Count == 0)
        {
            EmptyHint.Visibility = Visibility.Visible;
            return;
        }
        EmptyHint.Visibility = Visibility.Collapsed;

        var availH = Math.Max(60, BarsHost.ActualHeight > 0 ? BarsHost.ActualHeight : 140);
        long maxTotal = _points.Max(p => Math.Max(1L, p.ProxyBytes + p.DirectBytes));

        var proxyBrush = new SolidColorBrush(Color.FromArgb(255, 0, 120, 212));
        var directBrush = new SolidColorBrush(Color.FromArgb(255, 16, 185, 129));

        int labelStep = Math.Max(1, _points.Count / 8);

        for (int i = 0; i < _points.Count; i++)
        {
            BarsHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            AxisHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var pt = _points[i];
            var total = pt.ProxyBytes + pt.DirectBytes;
            var totalH = Math.Max(total > 0 ? 3.0 : 0.0, (double)total / maxTotal * (availH - 10));
            var proxyH = total > 0 ? (double)pt.ProxyBytes / total * totalH : 0;
            var directH = Math.Max(0, totalH - proxyH);

            var stack = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Center,
                Width = Math.Clamp(320.0 / Math.Max(6, _points.Count), 8, 28)
            };

            if (proxyH > 0)
            {
                stack.Children.Add(new Border
                {
                    Height = proxyH,
                    Background = proxyBrush,
                    CornerRadius = directH > 0 ? new CornerRadius(3, 3, 0, 0) : new CornerRadius(3)
                });
            }
            if (directH > 0)
            {
                stack.Children.Add(new Border
                {
                    Height = directH,
                    Background = directBrush,
                    CornerRadius = proxyH > 0 ? new CornerRadius(0, 0, 3, 3) : new CornerRadius(3)
                });
            }

            var localDt = DateTimeOffset.FromUnixTimeSeconds(pt.BucketUtc).ToLocalTime();
            var label = _groupByDay ? localDt.ToString("MM-dd") : localDt.ToString("HH:00");
            ToolTipService.SetToolTip(stack,
                $"{label}\n代理: {DomainUtils.FormatBytes(pt.ProxyBytes)}\n直连: {DomainUtils.FormatBytes(pt.DirectBytes)}");

            Grid.SetColumn(stack, i);
            BarsHost.Children.Add(stack);

            if (i % labelStep == 0 || i == _points.Count - 1)
            {
                var tb = new TextBlock
                {
                    Text = label,
                    FontSize = 10,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Opacity = 0.7
                };
                Grid.SetColumn(tb, i);
                AxisHost.Children.Add(tb);
            }
        }
    }
}
