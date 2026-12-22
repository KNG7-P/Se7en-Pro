using System;
using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using Se7enPro.Converters;
using Se7enPro.ViewModels;

namespace Se7enPro.Views;

public sealed class LogRow : FrameworkElement
{
    private const double MessageStart = 157;
    private FormattedText? _message;
    private Typeface? _face;
    private LogLine? _line;
    private double _dpi;

    public static readonly DependencyProperty IsDarkProperty = DependencyProperty.Register(
        nameof(IsDark), typeof(bool), typeof(LogRow), new FrameworkPropertyMetadata(true,
            FrameworkPropertyMetadataOptions.AffectsRender));

    public bool IsDark
    {
        get => (bool)GetValue(IsDarkProperty);
        set => SetValue(IsDarkProperty, value);
    }

    public LogRow()
    {
        DataContextChanged += (_, _) =>
        {
            _line = DataContext as LogLine;
            _message = null;
            InvalidateMeasure();
            InvalidateVisual();
        };
    }

    private FormattedText Text(string value, double size, Brush color) =>
        new(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, _face!, size, color, _dpi);

    protected override Size MeasureOverride(Size availableSize)
    {
        if (_line == null) return default;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var family = TextElement.GetFontFamily(this);
        if (_face == null || !_face.FontFamily.Equals(family) || _dpi != dpi)
        {
            _dpi = dpi;
            _face = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            _message = null;
        }
        var width = double.IsFinite(availableSize.Width) ? availableSize.Width : 800;
        if (_message == null)
        {
            _message = Text(_line.Message, 11.5, Brushes.Black);
            _message.LineHeight = 18;
            _message.Trimming = TextTrimming.None;
        }
        var textWidth = Math.Max(1, width - MessageStart);
        if (_message.MaxTextWidth != textWidth) _message.MaxTextWidth = textWidth;
        return new Size(width, Math.Max(18, Math.Ceiling(_message.Height)));
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_line == null || _message == null) return;
        var channel = _line.Channel;
        var dark = IsDark;
        dc.DrawText(Text(_line.Time, 11, TextElement.GetForeground(this)), new Point(0, 1));
        dc.DrawRoundedRectangle(LogPalette.ChipBackground(channel, dark), null, new Rect(72, 0, 76, 17), 5, 5);
        var label = Text(_line.ChannelLabel, 9.5, LogPalette.ChipForeground(channel, dark));
        dc.DrawText(label, new Point(110 - label.Width / 2, (17 - label.Height) / 2));
        _message.SetForegroundBrush(_line.Severity == LogSeverity.Plain
            ? LogPalette.Message(channel, dark) : LogPalette.Severity(_line.Severity, dark));
        dc.DrawText(_message, new Point(MessageStart, 0));
    }
}
