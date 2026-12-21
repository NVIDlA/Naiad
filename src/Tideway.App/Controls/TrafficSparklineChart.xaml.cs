using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Tideway.App.Services;
using Tideway.Core.Services;
using Windows.Foundation;

namespace Tideway.App.Controls;

public sealed partial class TrafficSparklineChart : UserControl
{
    private IReadOnlyList<SpeedPoint> _points = [];

    public TrafficSparklineChart()
    {
        InitializeComponent();
    }

    public void UpdateData(IReadOnlyList<SpeedPoint> points)
    {
        _points = points;
        Redraw();
    }

    private void OnChartSizeChanged(object sender, SizeChangedEventArgs e) => Redraw();

    private void Redraw()
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w <= 10 || h <= 10 || _points.Count == 0)
        {
            ProxyLine.Points.Clear();
            ProxyArea.Points.Clear();
            DirectLine.Points.Clear();
            DirectArea.Points.Clear();
            PeakLabel.Text = "0 B/s";
            return;
        }

        const int capacity = 60;
        long maxVal = 1024; // 最小 1 KB/s 刻度避免低速率贴顶震荡
        foreach (var p in _points)
        {
            var ptProxy = p.ProxyDown + p.ProxyUp;
            var ptDirect = p.DirectDown + p.DirectUp;
            if (ptProxy > maxVal) maxVal = ptProxy;
            if (ptDirect > maxVal) maxVal = ptDirect;
        }

        PeakLabel.Text = $"Peak {DomainUtils.FormatSpeed(maxVal)}";

        var proxyLinePts = new PointCollection();
        var proxyAreaPts = new PointCollection();
        var directLinePts = new PointCollection();
        var directAreaPts = new PointCollection();

        var stepX = w / (capacity - 1);
        var startSlot = Math.Max(0, capacity - _points.Count);
        var usableH = h - 12;

        for (int i = 0; i < _points.Count; i++)
        {
            var x = (startSlot + i) * stepX;
            var pVal = _points[i].ProxyDown + _points[i].ProxyUp;
            var dVal = _points[i].DirectDown + _points[i].DirectUp;

            var yProxy = h - 4 - (double)pVal / maxVal * usableH;
            var yDirect = h - 4 - (double)dVal / maxVal * usableH;

            proxyLinePts.Add(new Point(x, yProxy));
            directLinePts.Add(new Point(x, yDirect));
        }

        if (proxyLinePts.Count >= 2)
        {
            proxyAreaPts.Add(new Point(proxyLinePts[0].X, h));
            foreach (var pt in proxyLinePts) proxyAreaPts.Add(pt);
            proxyAreaPts.Add(new Point(proxyLinePts[^1].X, h));

            directAreaPts.Add(new Point(directLinePts[0].X, h));
            foreach (var pt in directLinePts) directAreaPts.Add(pt);
            directAreaPts.Add(new Point(directLinePts[^1].X, h));
        }

        ProxyLine.Points = proxyLinePts;
        ProxyArea.Points = proxyAreaPts;
        DirectLine.Points = directLinePts;
        DirectArea.Points = directAreaPts;
    }
}
