using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace OverTranslate.Layout;

/// <summary>
/// How big wrapped text comes out when a <see cref="TextBlock"/> lays it out, which is how every
/// overlay draws it.
/// </summary>
/// <remarks>
/// <para>Not <see cref="FormattedText"/> with a <c>MaxTextWidth</c>, which is what this replaced.
/// The two agree on every line they can break, and disagree on a run that cannot be broken and is
/// wider than the line: FormattedText keeps it whole and counts one line, TextBlock breaks it
/// anyway and draws two. A curly quote glues its neighbours into such a run (Unicode line breaking
/// gives it no break on either side), so "“如果你知道的話，”嗯……" measured three lines and drew
/// four. The box was built from the three, clipped the fourth, and the translation lost its first
/// line's top and its last line entirely — region-comic-en-4 over Youdao, which writes curly quotes
/// where Microsoft writes corner brackets. Swept over sizes and widths, every disagreement had the
/// TextBlock taller, so the measurement only ever came out short.</para>
///
/// <para>One TextBlock, reused: callers search a size downwards half a pixel at a time, and a new
/// element per step is allocation for nothing. Set and measured on the caller's thread only.</para>
/// </remarks>
internal sealed class WrappedTextMeasure
{
    private readonly TextBlock _block = new()
    {
        TextWrapping = TextWrapping.Wrap,
        TextTrimming = TextTrimming.None,
    };

    private bool _initialized;
    private string? _lastText;
    private System.Windows.Media.FontFamily? _lastFontFamily;
    private System.Windows.FontStyle _lastStyle;
    private FontWeight _lastWeight;
    private FontStretch _lastStretch;
    private double _lastFontSize;
    private double _lastLineHeight = double.NaN;
    private System.Windows.FlowDirection _lastFlowDirection;

    /// <param name="lineHeight">The drawn TextBlock's own LineHeight, or NaN for the font's.</param>
    public System.Windows.Size Measure(
        string text, Typeface typeface, double fontSize, double width,
        double lineHeight = double.NaN,
        System.Windows.FlowDirection flowDirection = System.Windows.FlowDirection.LeftToRight)
    {
        if (!_initialized)
        {
            _initialized = true;
            _block.Text = _lastText = text;
            _block.FontFamily = _lastFontFamily = typeface.FontFamily;
            _block.FontStyle = _lastStyle = typeface.Style;
            _block.FontWeight = _lastWeight = typeface.Weight;
            _block.FontStretch = _lastStretch = typeface.Stretch;
            _block.FontSize = _lastFontSize = fontSize;
            _block.LineHeight = _lastLineHeight = lineHeight;
            _block.FlowDirection = _lastFlowDirection = flowDirection;
        }
        else
        {
            if (!string.Equals(_lastText, text, StringComparison.Ordinal))
                _block.Text = _lastText = text;
            if (!Equals(_lastFontFamily, typeface.FontFamily))
                _block.FontFamily = _lastFontFamily = typeface.FontFamily;
            if (_lastStyle != typeface.Style)
                _block.FontStyle = _lastStyle = typeface.Style;
            if (_lastWeight != typeface.Weight)
                _block.FontWeight = _lastWeight = typeface.Weight;
            if (_lastStretch != typeface.Stretch)
                _block.FontStretch = _lastStretch = typeface.Stretch;
            if (!_lastFontSize.Equals(fontSize))
                _block.FontSize = _lastFontSize = fontSize;
            if (!_lastLineHeight.Equals(lineHeight))
                _block.LineHeight = _lastLineHeight = lineHeight;
            if (_lastFlowDirection != flowDirection)
                _block.FlowDirection = _lastFlowDirection = flowDirection;
        }

        _block.Measure(new System.Windows.Size(Math.Max(0, width), double.PositiveInfinity));
        return _block.DesiredSize;
    }
}
