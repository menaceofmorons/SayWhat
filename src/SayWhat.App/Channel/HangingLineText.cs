using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.TextFormatting;

namespace SayWhat.App.Channel;

public sealed class HangingLineText : FrameworkElement
{
    // TUNE: indent of wrapped rows as a share of the font size, about one character.
    public const double IndentShare = 0.6;

    public static readonly DependencyProperty SegmentsProperty = Register<IReadOnlyList<LineRun>?>(nameof(Segments), null);

    public static readonly DependencyProperty DimBrushProperty = Register<Brush>(nameof(DimBrush), Brushes.Gray);

    public static readonly DependencyProperty AlertBrushProperty = Register<Brush>(nameof(AlertBrush), Brushes.Red);

    public static readonly DependencyProperty ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner(typeof(HangingLineText));

    public static readonly DependencyProperty FontSizeProperty =
        TextElement.FontSizeProperty.AddOwner(typeof(HangingLineText));

    public static readonly DependencyProperty FontFamilyProperty =
        TextElement.FontFamilyProperty.AddOwner(typeof(HangingLineText));

    public IReadOnlyList<LineRun>? Segments
    {
        get => (IReadOnlyList<LineRun>?)GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    public Brush DimBrush
    {
        get => (Brush)GetValue(DimBrushProperty);
        set => SetValue(DimBrushProperty, value);
    }

    public Brush AlertBrush
    {
        get => (Brush)GetValue(AlertBrushProperty);
        set => SetValue(AlertBrushProperty, value);
    }

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public double FontSize
    {
        get => (double)GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    public FontFamily FontFamily
    {
        get => (FontFamily)GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == FontSizeProperty || e.Property == FontFamilyProperty)
        {
            InvalidateMeasure();
            InvalidateVisual();
        }
        else if (e.Property == ForegroundProperty)
        {
            InvalidateVisual();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = 0.0;
        var height = 0.0;
        Format(availableSize.Width, (row, x) =>
        {
            width = Math.Max(width, x + row.WidthIncludingTrailingWhitespace);
            height += row.Height;
        });
        return new Size(Math.Min(width, availableSize.Width), height);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var top = 0.0;
        Format(RenderSize.Width, (row, x) =>
        {
            row.Draw(drawingContext, new Point(x, top), InvertAxes.None);
            top += row.Height;
        });
    }

    private static DependencyProperty Register<T>(string name, T value) =>
        DependencyProperty.Register(
            name,
            typeof(T),
            typeof(HangingLineText),
            new FrameworkPropertyMetadata(
                value,
                FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    private void Format(double width, Action<TextLine, double> place)
    {
        if (Segments is not { Count: > 0 } segments)
        {
            return;
        }

        var source = new SegmentSource(segments, Ink);
        var paragraph = new Paragraph(Ink(LineInk.Plain));
        var indent = FontSize * IndentShare;
        var wraps = !double.IsInfinity(width);
        using var formatter = TextFormatter.Create();
        TextLineBreak? lineBreak = null;
        var length = segments.Sum(segment => segment.Text.Length);
        for (var index = 0; index < length;)
        {
            var x = index == 0 ? 0 : indent;
            using var row = formatter.FormatLine(
                source,
                index,
                wraps ? Math.Max(width - x, FontSize) : 0,
                paragraph,
                lineBreak);
            place(row, x);
            index += row.Length;
            lineBreak = row.GetTextLineBreak();
        }
    }

    private RunStyle Ink(LineInk ink) => new(
        new Typeface(FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
        FontSize,
        ink switch
        {
            LineInk.Dim => DimBrush,
            LineInk.Alert => AlertBrush,
            _ => Foreground,
        },
        VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private sealed class SegmentSource : TextSource
    {
        private readonly List<(int Start, string Text, TextRunProperties Style)> runs = [];

        public SegmentSource(IReadOnlyList<LineRun> segments, Func<LineInk, RunStyle> style)
        {
            var start = 0;
            foreach (var segment in segments.Where(segment => segment.Text.Length > 0))
            {
                var run = style(segment.Ink);
                PixelsPerDip = run.PixelsPerDip;
                runs.Add((start, segment.Text, run));
                start += segment.Text.Length;
            }
        }

        public override TextRun GetTextRun(int textSourceCharacterIndex)
        {
            foreach (var (start, text, style) in runs)
            {
                var offset = textSourceCharacterIndex - start;
                if (offset < text.Length)
                {
                    return new TextCharacters(text, offset, text.Length - offset, style);
                }
            }

            return new TextEndOfParagraph(1);
        }

        public override TextSpan<CultureSpecificCharacterBufferRange> GetPrecedingText(int textSourceCharacterIndexLimit) =>
            new(0, new CultureSpecificCharacterBufferRange(CultureInfo.CurrentUICulture, new CharacterBufferRange(string.Empty, 0, 0)));

        public override int GetTextEffectCharacterIndexFromTextSourceCharacterIndex(int textSourceCharacterIndex) =>
            textSourceCharacterIndex;
    }

    private sealed class RunStyle : TextRunProperties
    {
        public RunStyle(Typeface typeface, double size, Brush brush, double pixelsPerDip)
        {
            Typeface = typeface;
            FontRenderingEmSize = size;
            ForegroundBrush = brush;
            PixelsPerDip = pixelsPerDip;
        }

        public override Typeface Typeface { get; }

        public override double FontRenderingEmSize { get; }

        public override double FontHintingEmSize => FontRenderingEmSize;

        public override Brush ForegroundBrush { get; }

        public override Brush? BackgroundBrush => null;

        public override TextDecorationCollection? TextDecorations => null;

        public override TextEffectCollection? TextEffects => null;

        public override CultureInfo CultureInfo => CultureInfo.CurrentUICulture;
    }

    private sealed class Paragraph(TextRunProperties defaults) : TextParagraphProperties
    {
        public override FlowDirection FlowDirection => FlowDirection.LeftToRight;

        public override TextAlignment TextAlignment => TextAlignment.Left;

        public override double LineHeight => 0;

        public override bool FirstLineInParagraph => false;

        public override TextRunProperties DefaultTextRunProperties => defaults;

        public override TextWrapping TextWrapping => TextWrapping.Wrap;

        public override TextMarkerProperties? TextMarkerProperties => null;

        public override double Indent => 0;
    }
}
