using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;

namespace Dsh.Gui.Views;

public sealed class MarkdownView : UserControl
{
    public static readonly StyledProperty<string> TextProperty =
        AvaloniaProperty.Register<MarkdownView, string>(nameof(Text), "");

    private const int CollapseThresholdLines = 12;
    private const int RebuildSyncThreshold = 256;
    private const int CollapsedLineCount = 8;
    private const int MaxListLevel = 4;
    private const double BlockSpacing = 6;
    private const double InnerSpacing = 2;
    private const double ListIndentPerLevel = 16;
    private const double ListGap = 6;
    private const double BodyFontSize = 13.5;
    private const double CodeFontSize = 12.5;
    private const double CaptionFontSize = 11;
    private const double Heading1FontSize = 20;
    private const double Heading2FontSize = 17;
    private const double Heading3FontSize = 15;
    private const double CodeCornerRadius = 6;
    private const double CodePadding = 10;
    private const double QuoteBarWidth = 3;
    private const double QuotePadding = 10;
    private const string BulletMarker = "•";
    private const string DefaultCodeLanguage = "code";
    private const string MonoFontFallback = "Consolas, monospace";

    /**
     * 静态画刷用不可变实现: SolidColorBrush 带线程归属, 放进 static 字段就等于把"第一次用到它的那个 Dispatcher"
     * 钉死, 之后在别的 UI 线程上读它(例如把它格式化进字符串)会抛"calling thread cannot access this object"。
     */
    private static readonly IBrush TranslucentGray = new ImmutableSolidColorBrush(Color.FromArgb(0x28, 0x80, 0x80, 0x80));
    private static readonly InlineDelimiter[] InlineDelimiters =
    [
        new("`", false, false, true),
        new("***", true, true, false),
        new("**", true, false, false),
        new("*", false, true, false),
    ];

    private readonly StackPanel _root = new() { Orientation = Orientation.Vertical, Spacing = BlockSpacing };
    private readonly Dictionary<int, bool> _expandedCodeBlocks = [];
    private readonly List<Block> _blocks = [];
    private string _renderedText = "";
    private string _themeSignature = "";
    private bool _rebuildPosted;
    private double _fontScale = 1;
    private IBrush _primaryBrush = Brushes.Black;
    private IBrush _secondaryBrush = Brushes.Gray;
    private IBrush _codeBackground = TranslucentGray;
    private FontFamily _monoFont = FontFamily.Parse(MonoFontFallback);

    public MarkdownView()
    {
        Content = _root;
        ApplyTheme();
        ActualThemeVariantChanged += OnThemeVariantChanged;
        Rebuild(force: true);
    }

    public string Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    private bool IsDark => ActualThemeVariant == ThemeVariant.Dark;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty)
        {
            var next = change.NewValue as string ?? "";
            if (_renderedText.Length == 0 || Math.Abs(next.Length - _renderedText.Length) >= RebuildSyncThreshold)
                Rebuild(force: false);
            else
                QueueRebuild();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Application.Current is { } app)
            app.ResourcesChanged += OnAppResourcesChanged;
        var themeChanged = ApplyTheme();
        Rebuild(force: themeChanged);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (Application.Current is { } app)
            app.ResourcesChanged -= OnAppResourcesChanged;
        base.OnDetachedFromVisualTree(e);
    }

    /** 字号/主题资源变化后重建: 正文块的字号是构建期算出来的, 不会随 DynamicResource 自动刷新。 */
    private void OnAppResourcesChanged(object? sender, ResourcesChangedEventArgs e)
    {
        ApplyTheme();
        Rebuild(force: true);
    }

    private void OnThemeVariantChanged(object? sender, EventArgs e)
    {
        ApplyTheme();
        Rebuild(force: true);
    }

    private bool ApplyTheme()
    {
        var previousSignature = _themeSignature;
        _primaryBrush = ResolveBrush("Brush.Text.Primary", IsDark ? Brushes.White : Brushes.Black);
        _secondaryBrush = ResolveBrush("Brush.Text.Secondary", IsDark ? Brushes.Silver : Brushes.DimGray);
        _codeBackground = ResolveBrush("Brush.Bg.Inset", TranslucentGray);
        _monoFont = LookupResource("Font.Mono") as FontFamily ?? FontFamily.Parse(MonoFontFallback);
        _fontScale = ResolveFontSize("FontSize.Body", BodyFontSize) / BodyFontSize;
        _themeSignature = ThemeSignature();
        return !string.Equals(_themeSignature, previousSignature, StringComparison.Ordinal);
    }

    /**
     * 主题签名的取值方式必须是**跨线程安全**的。
     *
     * 早先这里把画刷直接格式化进插值字符串: SolidColorBrush.ToString() 会做线程归属校验,
     * 因此只要有一支画刷属于别的 Dispatcher(资源里换成可变画刷就会这样), 这里就抛异常。
     * 签名只用来回答"主题相关状态变了没", 用主题变体 + 资源命中情况 + 字体与字号就够了。
     */
    private string ThemeSignature()
        => string.Join('|',
            ActualThemeVariant?.ToString() ?? "-",
            LookupResource("Brush.Text.Primary") is null ? "0" : "1",
            LookupResource("Brush.Text.Secondary") is null ? "0" : "1",
            LookupResource("Brush.Bg.Inset") is null ? "0" : "1",
            _monoFont.ToString(),
            _fontScale.ToString(CultureInfo.InvariantCulture));

    private double BodySize => BodyFontSize * _fontScale;

    private double CodeSize => CodeFontSize * _fontScale;

    private double CaptionSize => CaptionFontSize * _fontScale;

    private double Scaled(double baseSize) => baseSize * _fontScale;

    private double ResolveFontSize(string key, double fallback) => LookupResource(key) is double value ? value : fallback;

    private IBrush ResolveBrush(string key, IBrush fallback) => LookupResource(key) as IBrush ?? fallback;

    private object? LookupResource(string key) => this.TryFindResource(key, out var value) ? value : null;

    private void QueueRebuild()
    {
        if (_rebuildPosted)
            return;
        _rebuildPosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            _rebuildPosted = false;
            Rebuild(force: false);
        }, DispatcherPriority.Background);
    }

    /**
     * 重建正文: 先把文本解析成块, 再只重建**内容变了**的那些块的控件。
     *
     * 流式追加只动最后一个块, 于是每次刷新从"清空整棵树 + 重建上百个控件 + 全量布局"
     * 降到"重建尾部那一个块"; 已经建好的块留在原地, 控件与布局缓存都还在。
     * force(主题/字号变化、代码块展开折叠)时整棵重建: 那里每个控件都要换画刷或字号。
     */
    private void Rebuild(bool force)
    {
        var text = Text;
        if (!force && string.Equals(text, _renderedText, StringComparison.Ordinal))
            return;
        _renderedText = text;
        var blocks = string.IsNullOrWhiteSpace(text) ? [] : ParseBlocks(text);
        var common = 0;
        if (!force)
        {
            while (common < blocks.Count && common < _blocks.Count && common < _root.Children.Count
                && _blocks[common].SameAs(blocks[common]))
                common += 1;
        }
        while (_root.Children.Count > common)
            _root.Children.RemoveAt(_root.Children.Count - 1);
        for (var index = common; index < blocks.Count; index += 1)
            _root.Children.Add(CreateBlock(blocks[index]));
        _blocks.Clear();
        _blocks.AddRange(blocks);
    }

    /** 把整份正文解析成块列表; 一次顺序扫过全文, 代价只与文本长度有关(与控件数量无关)。 */
    private static List<Block> ParseBlocks(string text)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var blocks = new List<Block>();
        var index = 0;
        while (index < lines.Length)
            index = ParseBlock(lines, index, blocks);
        return blocks;
    }

    private static int ParseBlock(string[] lines, int index, List<Block> blocks)
    {
        var line = lines[index];
        if (string.IsNullOrWhiteSpace(line))
            return index + 1;
        if (IsFence(line))
            return ParseCodeBlock(lines, index, blocks);
        if (ReadHeading(line) is { } heading)
        {
            blocks.Add(new Block { Kind = BlockKind.Heading, StartLine = index, Level = heading.Level, Text = heading.Content });
            return index + 1;
        }
        if (ReadListMarker(line) is not null)
            return ParseList(lines, index, blocks);
        if (ReadQuoteContent(line) is not null)
            return ParseQuote(lines, index, blocks);
        return ParseParagraph(lines, index, blocks);
    }

    private static int ParseParagraph(string[] lines, int index, List<Block> blocks)
    {
        var start = index;
        var content = new List<string>();
        while (index < lines.Length && IsParagraphLine(lines[index]))
        {
            content.Add(lines[index].Trim());
            index++;
        }
        blocks.Add(new Block { Kind = BlockKind.Paragraph, StartLine = start, Text = string.Join('\n', content) });
        return index;
    }

    private static int ParseList(string[] lines, int index, List<Block> blocks)
    {
        var start = index;
        var items = new List<ListItemBlock>();
        while (index < lines.Length && ReadListMarker(lines[index]) is { } marker)
        {
            items.Add(new ListItemBlock(marker.Marker, lines[index][marker.ContentStart..], marker.Level));
            index++;
        }
        blocks.Add(new Block { Kind = BlockKind.List, StartLine = start, Items = items });
        return index;
    }

    private static int ParseQuote(string[] lines, int index, List<Block> blocks)
    {
        var start = index;
        var content = new List<string>();
        while (index < lines.Length && ReadQuoteContent(lines[index]) is { } quoted)
        {
            content.Add(quoted);
            index++;
        }
        blocks.Add(new Block { Kind = BlockKind.Quote, StartLine = start, Lines = content });
        return index;
    }

    private static int ParseCodeBlock(string[] lines, int index, List<Block> blocks)
    {
        var start = index;
        var end = start + 1;
        while (end < lines.Length && !IsFence(lines[end]))
            end++;
        blocks.Add(new Block
        {
            Kind = BlockKind.Code,
            StartLine = start,
            Text = ReadLanguage(lines[start]),
            Lines = lines[(start + 1)..end],
        });
        return end < lines.Length ? end + 1 : end;
    }

    private Control CreateBlock(Block block) => block.Kind switch
    {
        BlockKind.Heading => CreateHeading(block),
        BlockKind.Paragraph => CreateSelectableText(block.Text),
        BlockKind.List => CreateList(block),
        BlockKind.Quote => CreateQuote(block),
        BlockKind.Code => CreateCodeBlock(block),
        _ => throw new InvalidOperationException($"unknown markdown block: {block.Kind}"),
    };

    private Control CreateHeading(Block block)
    {
        var control = CreateSelectableText(block.Text);
        control.FontSize = block.Level switch
        {
            1 => Scaled(Heading1FontSize),
            2 => Scaled(Heading2FontSize),
            _ => Scaled(Heading3FontSize),
        };
        control.FontWeight = FontWeight.SemiBold;
        return control;
    }

    private Control CreateList(Block block)
    {
        var items = new StackPanel { Orientation = Orientation.Vertical, Spacing = InnerSpacing };
        foreach (var item in block.Items)
            items.Children.Add(CreateListItem(item));
        return items;
    }

    private Control CreateListItem(ListItemBlock item)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Margin = new Thickness(item.Level * ListIndentPerLevel, 0, 0, 0),
        };
        grid.Children.Add(new TextBlock
        {
            Text = item.Marker,
            Foreground = _secondaryBrush,
            FontSize = BodySize,
            Margin = new Thickness(0, 0, ListGap, 0),
        });
        var text = CreateSelectableText(item.Content);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    private Control CreateQuote(Block block)
    {
        var content = new StackPanel { Orientation = Orientation.Vertical, Spacing = InnerSpacing };
        foreach (var quoted in block.Lines)
        {
            var text = CreateSelectableText(quoted);
            text.Foreground = _secondaryBrush;
            content.Children.Add(text);
        }
        return new Border
        {
            BorderBrush = _secondaryBrush,
            BorderThickness = new Thickness(QuoteBarWidth, 0, 0, 0),
            Padding = new Thickness(QuotePadding, 0, 0, 0),
            Child = content,
        };
    }

    private Control CreateCodeBlock(Block block)
    {
        var codeLines = block.Lines;
        var canToggle = codeLines.Count > CollapseThresholdLines;
        var isExpanded = !canToggle || (_expandedCodeBlocks.TryGetValue(block.StartLine, out var stored) && stored);
        IReadOnlyList<string> visible = isExpanded ? codeLines : [.. codeLines.Take(CollapsedLineCount)];
        var panel = new StackPanel { Orientation = Orientation.Vertical, Spacing = InnerSpacing };
        panel.Children.Add(new TextBlock
        {
            Text = block.Text,
            FontSize = CaptionSize,
            Foreground = _secondaryBrush,
        });
        panel.Children.Add(new SelectableTextBlock
        {
            Text = string.Join('\n', visible),
            FontFamily = _monoFont,
            FontSize = CodeSize,
            Foreground = _primaryBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        if (canToggle)
            panel.Children.Add(CreateCodeToggle(block.StartLine, codeLines.Count, isExpanded));
        return new Border
        {
            Background = _codeBackground,
            CornerRadius = new CornerRadius(CodeCornerRadius),
            Padding = new Thickness(CodePadding),
            Child = panel,
        };
    }

    private Button CreateCodeToggle(int blockStart, int totalLines, bool isExpanded)
    {
        var button = new Button
        {
            Content = isExpanded ? "折叠" : $"展开全部 {totalLines} 行",
            FontSize = CaptionSize,
            Foreground = _secondaryBrush,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 2, 8, 2),
            MinWidth = 0,
            MinHeight = 0,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        button.Click += (_, _) => ToggleCodeBlock(blockStart, isExpanded);
        return button;
    }

    private void ToggleCodeBlock(int blockStart, bool isExpanded)
    {
        _expandedCodeBlocks[blockStart] = !isExpanded;
        Rebuild(force: true);
    }

    private SelectableTextBlock CreateSelectableText(string text) => new()
    {
        TextWrapping = TextWrapping.Wrap,
        Foreground = _primaryBrush,
        FontSize = BodySize,
        Inlines = BuildInlines(text),
    };

    private InlineCollection BuildInlines(string text)
    {
        var inlines = new InlineCollection();
        var plain = new StringBuilder();
        var index = 0;
        while (index < text.Length)
        {
            var (next, bold, italic, code, content) = ReadInlineSegment(text, index);
            if (content is null)
            {
                plain.Append(text[index]);
                index++;
                continue;
            }
            FlushPlain(inlines, plain);
            inlines.Add(CreateRun(content, bold, italic, code));
            index = next;
        }
        FlushPlain(inlines, plain);
        return inlines;
    }

    private static (int Next, bool Bold, bool Italic, bool Code, string? Content) ReadInlineSegment(string text, int index)
    {
        foreach (var delimiter in InlineDelimiters)
        {
            // 每个字符都会问一次: 先比定界符本身(常数个字符), 再整段找收尾。
            // 反过来(每次都在全文里找下一个定界符)会让整段扫描退化成 O(n²), 长段落能卡上秒级。
            if (!text.AsSpan(index).StartsWith(delimiter.Token, StringComparison.Ordinal))
                continue;
            var end = text.IndexOf(delimiter.Token, index + delimiter.Token.Length, StringComparison.Ordinal);
            if (end < 0)
                continue;
            var content = text[(index + delimiter.Token.Length)..end];
            return (end + delimiter.Token.Length, delimiter.Bold, delimiter.Italic, delimiter.Code, content);
        }
        return (index, false, false, false, null);
    }

    private Run CreateRun(string content, bool bold, bool italic, bool code)
    {
        var run = new Run(content);
        if (bold)
            run.FontWeight = FontWeight.Bold;
        if (italic)
            run.FontStyle = FontStyle.Italic;
        if (code)
        {
            run.FontFamily = _monoFont;
            run.Background = _codeBackground;
        }
        return run;
    }

    private static void FlushPlain(InlineCollection inlines, StringBuilder plain)
    {
        if (plain.Length == 0)
            return;
        inlines.Add(new Run(plain.ToString()));
        plain.Clear();
    }

    private static bool IsFence(string line) => line.TrimStart().StartsWith("```", StringComparison.Ordinal);

    private static string ReadLanguage(string fenceLine)
    {
        var info = fenceLine.TrimStart()[3..].Trim();
        var separator = info.IndexOf(' ');
        var language = separator < 0 ? info : info[..separator];
        return language.Length == 0 ? DefaultCodeLanguage : language;
    }

    private static Heading? ReadHeading(string line)
    {
        var hashes = 0;
        while (hashes < line.Length && line[hashes] == '#')
            hashes++;
        if (hashes is 0 or > 6)
            return null;
        if (hashes < line.Length && line[hashes] != ' ')
            return null;
        return new Heading(hashes, line[hashes..].Trim());
    }

    private static ListMarker? ReadListMarker(string line)
    {
        var spaces = 0;
        while (spaces < line.Length && line[spaces] == ' ')
            spaces++;
        var rest = line[spaces..];
        var level = Math.Min(spaces / 2, MaxListLevel);
        if (rest.StartsWith("- ", StringComparison.Ordinal) || rest.StartsWith("* ", StringComparison.Ordinal))
            return new ListMarker(BulletMarker, "- ".Length, level);
        var digits = 0;
        while (digits < rest.Length && char.IsAsciiDigit(rest[digits]))
            digits++;
        if (digits == 0 || digits + 1 >= rest.Length || rest[digits] != '.' || rest[digits + 1] != ' ')
            return null;
        return new ListMarker(rest[..(digits + 1)], digits + 2, level);
    }

    private static string? ReadQuoteContent(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.Length == 0 || trimmed[0] != '>')
            return null;
        return trimmed[1..].TrimStart();
    }

    private static bool IsParagraphLine(string line)
        => !string.IsNullOrWhiteSpace(line)
           && !IsFence(line)
           && ReadHeading(line) is null
           && ReadListMarker(line) is null
           && ReadQuoteContent(line) is null;

    private enum BlockKind
    {
        Heading,
        Paragraph,
        List,
        Quote,
        Code,
    }

    /**
     * 一个块的全部渲染输入(外加它起始的行号: 代码块的展开状态按它记)。
     *
     * 内容没变就复用已经建好的控件: 流式追加只改尾部那个块, 前面的块因此一帧都不用重建。
     */
    private sealed record Block
    {
        public required BlockKind Kind { get; init; }
        public required int StartLine { get; init; }
        /** 标题/段落正文, 代码块的语言名。 */
        public string Text { get; init; } = "";
        /** 标题级别。 */
        public int Level { get; init; }
        public IReadOnlyList<ListItemBlock> Items { get; init; } = [];
        /** 引用的一行行内容, 或代码块里的代码行。 */
        public IReadOnlyList<string> Lines { get; init; } = [];

        public bool SameAs(Block other)
        {
            if (Kind != other.Kind || StartLine != other.StartLine)
                return false;
            return Kind switch
            {
                BlockKind.Heading => Level == other.Level && string.Equals(Text, other.Text, StringComparison.Ordinal),
                BlockKind.Paragraph => string.Equals(Text, other.Text, StringComparison.Ordinal),
                BlockKind.List => SameItems(other),
                BlockKind.Quote => Lines.SequenceEqual(other.Lines, StringComparer.Ordinal),
                BlockKind.Code => string.Equals(Text, other.Text, StringComparison.Ordinal)
                    && Lines.SequenceEqual(other.Lines, StringComparer.Ordinal),
                _ => false,
            };
        }

        private bool SameItems(Block other)
        {
            if (Items.Count != other.Items.Count)
                return false;
            for (var index = 0; index < Items.Count; index += 1)
                if (Items[index] != other.Items[index])
                    return false;
            return true;
        }
    }

    private readonly record struct ListItemBlock(string Marker, string Content, int Level);

    private readonly record struct Heading(int Level, string Content);

    private readonly record struct ListMarker(string Marker, int ContentStart, int Level);

    private readonly record struct InlineDelimiter(string Token, bool Bold, bool Italic, bool Code);
}
