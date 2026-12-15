using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dsh.Gui.Views;

namespace Dsh.Tests;

/**
 * MarkdownView 的增量重建契约: 流式追加只重建尾部变化的块, 前面已建好的控件原样留着;
 * 块解析/内联格式/代码块展开与之前整树重建时行为一致。
 */
[Collection(GuiSerialCollection.CollectionName)]
public sealed class MarkdownIncrementalRebuildTests
{
    [Fact]
    public async Task AppendingText_ReusesUnchangedBlocks() => await HeadlessGui.RunAsync(() =>
    {
        var markdown = new MarkdownView
        {
            Text = "# 标题\n\n第一段正文。\n\n```csharp\nvar value = 1;\n```",
        };
        var window = new Window { Width = 640, Height = 480, Content = markdown };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var root = Assert.IsType<StackPanel>(markdown.Content);
            Assert.Equal(3, root.Children.Count);
            var heading = root.Children[0];
            var paragraph = root.Children[1];
            var code = root.Children[2];

            markdown.Text += "\n\n第二段正文。";
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(4, root.Children.Count);
            Assert.Same(heading, root.Children[0]);
            Assert.Same(paragraph, root.Children[1]);
            Assert.Same(code, root.Children[2]);
            Assert.Contains("第二段正文。", VisibleText(root.Children[3]), StringComparison.Ordinal);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    });

    [Fact]
    public async Task EditingAnEarlierBlock_RebuildsFromThatBlockOnward() => await HeadlessGui.RunAsync(() =>
    {
        var markdown = new MarkdownView { Text = "# 标题\n\n第一段。\n\n第二段。" };
        var window = new Window { Width = 640, Height = 480, Content = markdown };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var root = Assert.IsType<StackPanel>(markdown.Content);
            Assert.Equal(3, root.Children.Count);
            var heading = root.Children[0];
            var first = root.Children[1];
            var second = root.Children[2];

            markdown.Text = "# 标题\n\n改过的第一段。\n\n第二段。";
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();

            Assert.Same(heading, root.Children[0]);
            Assert.NotSame(first, root.Children[1]);
            Assert.NotSame(second, root.Children[2]);
            Assert.Contains("改过的第一段。", VisibleText(root.Children[1]), StringComparison.Ordinal);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    });

    [Fact]
    public async Task InlineMarkup_IsFormattedAsRuns() => await HeadlessGui.RunAsync(() =>
    {
        var markdown = new MarkdownView { Text = "普通 **粗体** *斜体* `代码` ***两者*** 结尾" };
        var window = new Window { Width = 640, Height = 480, Content = markdown };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var root = Assert.IsType<StackPanel>(markdown.Content);
            var paragraph = Assert.IsType<SelectableTextBlock>(Assert.Single(root.Children));
            var runs = paragraph.Inlines!.OfType<Run>().ToList();
            var bold = Assert.Single(runs, run => run.Text == "粗体");
            Assert.Equal(FontWeight.Bold, bold.FontWeight);
            var italic = Assert.Single(runs, run => run.Text == "斜体");
            Assert.Equal(FontStyle.Italic, italic.FontStyle);
            var code = Assert.Single(runs, run => run.Text == "代码");
            Assert.NotNull(code.FontFamily);
            var both = Assert.Single(runs, run => run.Text == "两者");
            Assert.Equal(FontWeight.Bold, both.FontWeight);
            Assert.Equal(FontStyle.Italic, both.FontStyle);
            Assert.Contains("普通 ", VisibleText(paragraph), StringComparison.Ordinal);
            Assert.Contains(" 结尾", VisibleText(paragraph), StringComparison.Ordinal);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    });

    [Fact]
    public async Task CodeBlockToggle_ExpandsTheCollapsedLines() => await HeadlessGui.RunAsync(() =>
    {
        var lines = Enumerable.Range(0, 20).Select(index => $"var line{index} = {index};");
        var markdown = new MarkdownView { Text = $"```csharp\n{string.Join('\n', lines)}\n```" };
        var window = new Window { Width = 640, Height = 480, Content = markdown };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var root = Assert.IsType<StackPanel>(markdown.Content);
            var border = Assert.IsType<Border>(Assert.Single(root.Children));
            Assert.Contains("var line0 = 0;", VisibleText(border), StringComparison.Ordinal);
            Assert.DoesNotContain("var line19 = 19;", VisibleText(border), StringComparison.Ordinal);

            var toggle = border.GetVisualDescendants().OfType<Button>().Single();
            Assert.Contains("展开全部 20 行", VisibleText(toggle), StringComparison.Ordinal);
            toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();

            var expanded = Assert.IsType<Border>(Assert.Single(root.Children));
            Assert.NotSame(border, expanded);
            Assert.Contains("var line19 = 19;", VisibleText(expanded), StringComparison.Ordinal);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    });

    private static string VisibleText(Control control) => control switch
    {
        SelectableTextBlock selectable => selectable.Inlines is { Count: > 0 } inlines
            ? string.Concat(inlines.OfType<Run>().Select(run => run.Text))
            : selectable.Text ?? "",
        TextBlock block => block.Inlines is { Count: > 0 } inlines
            ? string.Concat(inlines.OfType<Run>().Select(run => run.Text))
            : block.Text ?? "",
        _ => string.Concat(control.GetVisualDescendants().OfType<TextBlock>().Select(VisibleText)),
    };
}
