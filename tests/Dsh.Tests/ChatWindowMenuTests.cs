using Dsh.Runtime;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Ide.History;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.Tui;
using System.Globalization;
using System.Text.RegularExpressions;
using static Dsh.Tests.IdeHistoryTestContext;
using Dsh.Ide;
using Dsh.Agent;

namespace Dsh.Tests;

public class ChatWindowMenuTests : IDisposable
{
    private readonly string _homeDir = Path.Combine(
        Path.Combine(TempTree.RepositoryRoot, "tests/.scratch/test-homes"),
        Guid.NewGuid().ToString("N"));

    private AgentLoopAgent? _lastAgent;

    [Fact]
    public async Task Slash_Opens_Command_Popup_With_All_Commands()
    {
        using var chat = await CreateChat();

        TuiKeys.Type(chat, "/");

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("model", frame);
        Assert.Contains("mcp", frame);
        Assert.Contains("session", frame);
        Assert.Contains("Commands", frame);
    }

    [Theory]
    [InlineData("/new")]
    [InlineData("/resume")]
    [InlineData("/detach")]
    [InlineData("/gpu")]
    public async Task Slash_Filters_Popup_To_Tui_Local_Commands(string typed)
    {
        using var chat = await CreateChat();

        TuiKeys.Type(chat, typed);

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains(typed[1..], frame);
    }

    [Fact]
    public async Task LocalCommandDescriptors_Expose_Exit_But_Not_Quit()
    {
        using var chat = await CreateChat();

        var names = chat.LocalCommandDescriptors.Select(descriptor => descriptor.Name).ToList();

        Assert.Contains("exit", names);
        Assert.Contains("new", names);
        Assert.Contains("resume", names);
        Assert.Contains("detach", names);
        Assert.Contains("gpu", names);
        Assert.DoesNotContain("quit", names);
    }

    /** 命令浮层每条命令右侧带解说词(本地命令描述)。 */
    [Fact]
    public async Task Slash_Menu_Shows_Command_Descriptions()
    {
        using var chat = await CreateChat();
        TuiKeys.Type(chat, "/");
        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("exit", frame);
        Assert.Contains("退出 TUI", frame);
        Assert.Contains("detach", frame);
        Assert.Contains("脱离会话, 交给宿主继续跑", frame);
    }

    /** 正文区滚轮在命令浮层打开时滚动候选(与 ^/v 等价)。 */
    [Fact]
    public async Task Wheel_Scrolls_Command_Menu()
    {
        using var chat = await CreateChat();
        var layout = LayoutEngine.Calculate(100, 30);
        TuiKeys.Type(chat, "/");
        var grid = DrawGrid(chat, 100, 30);
        var before = SelectedRow(grid, layout);
        Assert.True(before >= 0, "浮层应有选中项");

        // 滚轮向下 = delta<0 > 高亮下移。
        chat.HandleMouseWheel(-3, 5, 5, layout);
        chat.HandleMouseWheel(-3, 5, 5, layout);

        var after = SelectedRow(DrawGrid(chat, 100, 30), layout);
        Assert.True(after > before, $"滚轮向下后选中项应下移: {before} -> {after}");
    }

    private static int SelectedRow(CellGrid grid, UiLayout layout)
    {
        for (var y = layout.Main.Y; y < layout.Main.Bottom; y++)
        {
            for (var x = layout.Main.X; x < layout.Main.Right; x++)
            {
                if (grid[x, y].Character == '>')
                    return y;
            }
        }

        return -1;
    }

    [Fact]
    public async Task Slash_Menu_Popup_Border_Is_Intact()
    {
        using var chat = await CreateChat();

        TuiKeys.Type(chat, "/");

        var lines = TuiFrame.Text(chat, 100, 30).Split('\n');
        var top = Array.FindIndex(lines, line => line.Contains('┌'));
        Assert.True(top >= 0, "命令浮层未绘制");
        Assert.Contains('┐', lines[top]);
        var bottom = Array.FindLastIndex(lines, line => line.Contains('└'));
        Assert.True(bottom >= top, "命令浮层下边框缺失");
        Assert.Contains('┘', lines[bottom]);
    }

    [Fact]
    public async Task Popup_Interior_Does_Not_Show_Transcript_Text()
    {
        var cjk = string.Concat(Enumerable.Repeat("项目记忆与快捷键", 8));
        using var chat = await CreateChat((_, commands) => commands.Register(new CommandDefinition
        {
            Name = "cjk",
            Description = "dump cjk",
            Handler = _ => Task.FromResult<CommandResult>(new CommandResult.Success(cjk)),
        }));

        TuiKeys.Type(chat, "/cjk");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => TuiFrame.Text(chat, 100, 30).Contains("项目记忆"));
        TuiKeys.Press(chat, ConsoleKey.Tab);
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await Task.Delay(30, TestContext.Current.CancellationToken);

        TuiKeys.Type(chat, "/");
        var grid = DrawGrid(chat, 100, 30);

        int top = -1, left = -1, right = -1, bottom = -1;
        for (var y = 0; y < grid.Height; y++)
        {
            for (var x = 0; x < grid.Width; x++)
            {
                var glyph = grid[x, y].Character;
                if (glyph == '┌') { top = y; left = x; }
                if (glyph == '┐' && y == top) right = x;
                if (glyph == '└') bottom = y;
            }
        }

        Assert.True(top >= 0 && bottom > top && left >= 0 && right > left, "命令浮层未找到边框");
        var mainWidth = LayoutEngine.Calculate(100, 30).Main.Width;
        // 浮层覆盖的整行(含边框行)都不应残留正文: 否则正文会从浮层左右两侧露出来。
        for (var y = top; y <= bottom; y++)
        {
            var row = RowText(grid, y, 0, mainWidth);
            Assert.DoesNotContain("项目", row);
            Assert.DoesNotContain("快捷", row);
        }
    }

    /** 正文与右侧栏不得互相越界: 正文列不出现右栏独有标记, 且分隔列是竖线。 */
    [Fact]
    public async Task Transcript_And_Right_Panel_Do_Not_Bleed_Across_Divider()
    {
        var cjk = string.Concat(Enumerable.Repeat("项目记忆与快捷键测试", 8));
        using var chat = await CreateChat((_, commands) => commands.Register(new CommandDefinition
        {
            Name = "cjk",
            Description = "dump cjk",
            Handler = _ => Task.FromResult<CommandResult>(new CommandResult.Success(cjk)),
        }));

        TuiKeys.Type(chat, "/cjk");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => TuiFrame.Text(chat, 100, 30).Contains("项目记忆"));

        const int width = 200;
        const int height = 50;
        var layout = LayoutEngine.Calculate(width, height);
        var grid = DrawGrid(chat, width, height);
        var divider = layout.RightPanel.X - 1;
        for (var y = layout.Main.Y; y < layout.Main.Bottom; y++)
        {
            var main = RowText(grid, y, layout.Main.X, layout.Main.Width);
            Assert.DoesNotContain("Ctrl+X N 新会话", main);
            Assert.DoesNotContain("Git 变更", main);
            Assert.Equal('│', grid[divider, y].Character);
        }
    }

    /** 侧栏被拖得很宽(持久化 sidebarWidth)时, 正文不得越过分隔线写进右栏。 */
    [Fact]
    public async Task Wide_Sidebar_Does_Not_Overflow_Transcript_Into_Panel()
    {
        var cjk = string.Concat(Enumerable.Repeat("项目记忆与快捷键测试", 8));
        using var chat = await CreateChat((_, commands) => commands.Register(new CommandDefinition
        {
            Name = "cjk",
            Description = "dump cjk",
            Handler = _ => Task.FromResult<CommandResult>(new CommandResult.Success(cjk)),
        }));

        TuiKeys.Type(chat, "/cjk");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => TuiFrame.Text(chat, 100, 30).Contains("项目记忆"));

        const int width = 200;
        const int height = 25;
        var layout = LayoutEngine.Calculate(width, height);
        var divider = layout.RightPanel.X - 1;
        chat.HandleMouseClick(divider, 1, layout);
        chat.HandleMouseDrag(29, 1, layout);
        chat.HandleMouseRelease(29, 1, layout);

        var effective = LayoutEngine.Calculate(width, height, 170, null);
        var grid = DrawGrid(chat, width, height);
        for (var y = 0; y < effective.Main.Height; y++)
        {
            var main = RowText(grid, y, 0, effective.Main.Width);
            Assert.DoesNotContain("Ctrl+X N 新会话", main);
        }
    }

    /** 用真实持久化布局参数(sidebarWidth=49, inputHeight=2)横扫宽度: 任何宽度下正文都不该出现右栏内容。 */
    [Fact]
    public async Task Transcript_Never_Shows_Panel_Content_Across_Widths()
    {
        using var chat = await CreateChat((_, commands) => commands.Register(new CommandDefinition
        {
            Name = "cjk",
            Description = "dump cjk",
            Handler = _ => Task.FromResult<CommandResult>(new CommandResult.Success(string.Concat(Enumerable.Repeat("项目记忆与快捷键测试", 10)))),
        }));

        TuiKeys.Type(chat, "/cjk");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => TuiFrame.Text(chat, 100, 30).Contains("项目记忆"));

        for (var width = 40; width <= 260; width++)
        {
            var layout = LayoutEngine.Calculate(width, 30, 49, 2);
            var grid = new CellGrid(width, 30);
            chat.Draw(grid, layout);
            for (var y = 0; y < layout.Main.Height; y++)
            {
                var main = RowText(grid, y, 0, layout.Main.Width);
                Assert.True(
                    !main.Contains("Ctrl+X N 新会话"),
                    $"width={width} y={y} 正文区出现右栏内容: [{main}]");
            }
        }
    }

    /** 多行命令输出(内嵌 \n)必须切成独立网格行, 绝不能把 '\n' 当格子写进网格(否则终端渲染时会真换行, 内容错位/互相插入)。 */
    [Fact]
    public async Task MultiLine_Command_Output_Splits_Into_Rows()
    {
        using var chat = await CreateChat((_, commands) => commands.Register(new CommandDefinition
        {
            Name = "multi",
            Description = "multiline",
            Handler = _ => Task.FromResult<CommandResult>(new CommandResult.Success("第一行\n第二行\r\n第三行")),
        }));

        TuiKeys.Type(chat, "/multi");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => TuiFrame.Text(chat, 100, 30).Contains("第一行"));

        var grid = DrawGrid(chat, 100, 30);
        for (var y = 0; y < grid.Height; y++)
            for (var x = 0; x < grid.Width; x++)
                Assert.True(grid[x, y].Character is not ('\n' or '\r'), $"网格 ({x},{y}) 含控制字符");

        var rows = TuiFrame.Text(chat, 100, 30).Split('\n');
        Assert.Contains(rows, row => row.Contains("第一行"));
        Assert.Contains(rows, row => row.Contains("第二行"));
        Assert.Contains(rows, row => row.Contains("第三行"));
    }

    [Fact]
    public void WrapSingleLine_Splits_Embedded_Newlines()
    {
        var output = new List<string>();
        ChatPane.WrapSingleLine("a\nb", 10, output);
        Assert.Equal(["a", "b"], output);

        output.Clear();
        ChatPane.WrapSingleLine("a\r\nb", 10, output);
        Assert.Equal(["a", "b"], output);
    }

    /** 表情(✅ 等东亚宽度 W 的符号)按两格计: 少算会把整行撑出窗格, 让分屏分隔线错位、字符溢到相邻区域。 */
    [Fact]
    public void WrapSingleLine_Counts_Wide_Emoji_As_Two_Cells()
    {
        var output = new List<string>();
        ChatPane.WrapSingleLine("✅✅✅✅✅", 9, output);
        Assert.Equal(["✅✅✅✅", "✅"], output);
    }

    [Fact]
    public async Task Slash_m_Filters_Popup_To_Matching_Commands()
    {
        using var chat = await CreateChat();

        TuiKeys.Type(chat, "/m");

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("> mcp", frame);
        Assert.Contains("model", frame);
        Assert.DoesNotContain("> session", frame);
    }

    [Fact]
    public async Task Tab_On_Model_Opens_Argument_Menu_With_Provider_Models()
    {
        using var chat = await CreateChat();

        TuiKeys.Type(chat, "/model");
        TuiKeys.Press(chat, ConsoleKey.Tab);

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("deepseek-official/deepseek-v4-flash", frame);

        TuiKeys.Type(chat, "pro");
        frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("> deepseek-official/deepseek-v4-pro", frame);
        Assert.DoesNotContain("> deepseek-official/deepseek-v4-flash", frame);
    }

    [Fact]
    public async Task Esc_From_Argument_Returns_To_Command_List()
    {
        using var chat = await CreateChat();

        TuiKeys.Type(chat, "/model");
        TuiKeys.Press(chat, ConsoleKey.Tab);
        TuiKeys.Press(chat, ConsoleKey.Escape);

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("Commands", frame);
        Assert.Contains("mcp", frame);
    }

    /** 首 token 不是已知命令时按"用户写错了"处理: 整行作为普通消息发给模型, 不再报 unknown command。 */
    [Fact]
    public async Task Enter_On_Unknown_Command_Sends_It_As_Message()
    {
        using var chat = await CreateChat();

        TuiKeys.Type(chat, "/xyz");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => SentUserTexts().Contains("/xyz"));

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.DoesNotContain("unknown command", frame);
        Assert.DoesNotContain("> /xyz", frame);
        Assert.Contains(SentUserTexts(), text => text == "/xyz");
    }

    /** /gpu 是二级选单: 回车进参数浮层列出 auto 与各卡, 选中只回填命令, 再回车才写入。 */
    [Fact]
    public async Task Gpu_Opens_Selection_Menu_And_Persists_Choice()
    {
        using var chat = await CreateChat();

        TuiKeys.Type(chat, "/gpu");
        TuiKeys.Press(chat, ConsoleKey.Enter);

        var labels = GpuCatalog.SelectionLabels();
        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains(labels[0], frame);
        // 不是直接执行: 停在参数选单, 没有打印 usage/note。
        Assert.DoesNotContain("usage: /gpu <number|name>", frame);

        // 选中高亮项(auto) > 只回填命令, 不执行。
        TuiKeys.Press(chat, ConsoleKey.Enter);
        frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains($"> /gpu {labels[0]}", frame);

        // 再回车才执行并写入。
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => TuiFrame.Text(chat, 100, 30).Contains("gpu: selected"));
        Assert.Contains("gpu: selected auto (system default)", TuiFrame.Text(chat, 100, 30));
        Assert.Equal(GpuCatalog.AutoAdapter, GpuCatalog.LoadSelectedAdapter(HarnessHome.Resolve(_homeDir)));

        // 有卡环境: 选第二项(第一张卡)并验证落盘。
        var adapters = GpuCatalog.ListAdapters();
        if (adapters.Count == 0 || labels.Count < 2)
            return;

        TuiKeys.Type(chat, "/gpu");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        TuiKeys.Press(chat, ConsoleKey.DownArrow);
        TuiKeys.Press(chat, ConsoleKey.Enter);
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => TuiFrame.Text(chat, 100, 30).Contains("gpu: selected"));
        var stored = GpuCatalog.SelectionIdOf(adapters[0]);
        Assert.Contains($"gpu: selected {stored}", TuiFrame.Text(chat, 100, 30));
        Assert.Equal(stored, GpuCatalog.LoadSelectedAdapter(HarnessHome.Resolve(_homeDir)));
    }

    [Fact]
    public async Task Gpu_Rejects_Invalid_Selection()
    {
        using var chat = await CreateChat();

        TuiKeys.Type(chat, "/gpu 999");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => TuiFrame.Text(chat, 100, 30).Contains("gpu: invalid selection '999'"));

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("gpu: invalid selection '999'", frame);
        Assert.Equal(GpuCatalog.AutoAdapter, GpuCatalog.LoadSelectedAdapter(HarnessHome.Resolve(_homeDir)));
    }

    [Fact]
    public async Task CtrlC_Twice_Requests_Exit_With_Status_Hint()
    {
        using var chat = await CreateChat();

        TuiKeys.PressCtrl(chat, ConsoleKey.C);
        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("再按一次 Ctrl+C 退出", frame);
        Assert.False(chat.ExitRequested);

        TuiKeys.PressCtrl(chat, ConsoleKey.C);
        Assert.True(chat.ExitRequested);
    }

    [Fact]
    public async Task CtrlX_Then_S_Opens_Session_Candidates()
    {
        using var chat = await CreateChat();

        TuiKeys.PressCtrl(chat, ConsoleKey.X);
        TuiKeys.Press(chat, ConsoleKey.S);

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("Session id or title", frame);
    }

    /** 命令阶段 Tab 选中命令并列出候选; 参数阶段由 Enter 采纳候选并回填命令, 再按一次才发送。 */
    [Fact]
    public async Task Tab_On_Reasoning_Lists_Efforts_And_Confirms_Command()
    {
        using var chat = await CreateChat((ctx, commands) =>
        {
            _ = new LlmRuntime(ctx).RegisterAdapter(["deepseek-official"], EffortAdapter());
            _ = ReasoningCommand.Register(ctx);
        });

        TuiKeys.Type(chat, "/reasoning");
        TuiKeys.Press(chat, ConsoleKey.Tab);

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("Reasoning effort", frame);
        Assert.Contains("low", frame);
        Assert.Contains("high", frame);

        TuiKeys.Press(chat, ConsoleKey.DownArrow);
        TuiKeys.Press(chat, ConsoleKey.Enter);

        frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("> /reasoning high", frame);
        Assert.DoesNotContain("reasoning effort set to high", frame);

        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => TuiFrame.Text(chat, 100, 30).Contains("reasoning effort set to high"));

        frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("reasoning effort set to high", frame);
    }

    [Fact]
    public async Task Model_Label_Updates_After_Model_Switch()
    {
        using var chat = await CreateChat((ctx, commands) =>
        {
            _ = new LlmRuntime(ctx).RegisterAdapter(["deepseek-official"], EffortAdapter());
            _ = ModelCommand.Register(ctx, HarnessHome.Resolve(_homeDir));
        }, model: "m-a", stubModelCommand: false);

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("model: deepseek-official/m-a", frame);

        TuiKeys.Type(chat, "/model deepseek-official/m-b");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => TuiFrame.Text(chat, 100, 30).Contains("model: deepseek-official/m-b"));

        frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("model: deepseek-official/m-b", frame);
        Assert.Contains("deepseek-official - m-b", frame);
        Assert.DoesNotContain("m-a", frame);
    }

    [Fact]
    public async Task Long_Command_Output_Folds_And_Expands()
    {
        var rows = string.Join('\n', Enumerable.Range(1, 12).Select(index => $"row-{index} {new string('x', 40)}"));
        using var chat = await CreateChat((ctx, commands) => _ = commands.Register(new CommandDefinition
        {
            Name = "dump",
            Description = "Dump long output",
            Handler = _ => Task.FromResult<CommandResult>(new CommandResult.Success(rows)),
        }));

        TuiKeys.Type(chat, "/dump");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => chat.InputPane.Result.IsActive);

        // 命令结果进浮层(Info), 转录里不出现: 两者混在一起用户分不清哪句是自己说的。
        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("row-1", frame);
        Assert.True(chat.InputPane.Result.IsActive);

        TuiKeys.Press(chat, ConsoleKey.Escape);

        frame = TuiFrame.Text(chat, 100, 30);
        Assert.DoesNotContain("row-1", frame);
        Assert.False(chat.InputPane.Result.IsActive);
    }


    /** 回车在命令上有候选时=选中: "/model" 回车应进入参数浮层(面板), 而不是执行命令打印模型列表。 */
    [Fact]
    public async Task Enter_On_Model_Opens_Argument_Menu_Instead_Of_Executing()
    {
        using var chat = await CreateChat();

        TuiKeys.Type(chat, "/model");
        TuiKeys.Press(chat, ConsoleKey.Enter);

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("Provider/model", frame);
        Assert.False(chat.ExitRequested);
    }

    /** 浮层里选中命令只回填输入行, 不发送执行。 */
    [Fact]
    public async Task Enter_On_Highlighted_Command_Selects_It()
    {
        using var chat = await CreateChat();

        TuiKeys.Type(chat, "/");
        TuiKeys.Press(chat, ConsoleKey.DownArrow);
        TuiKeys.Press(chat, ConsoleKey.Enter);

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("> /model", frame);
        Assert.Contains("Provider/model", frame);
    }

    /** 部分输入的命令由浮层补全: 只回填不执行(防 "/m" 直接执行 "/mcp")。 */
    [Fact]
    public async Task Enter_On_Partial_Command_Completes_Without_Executing()
    {
        using var chat = await CreateChat();

        TuiKeys.Type(chat, "/m");
        TuiKeys.Press(chat, ConsoleKey.Enter);

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("> /mcp", frame);
        Assert.DoesNotContain("mcp command ran", frame);
    }

    /** 参数由浮层选中只回填完整命令(不执行), 再按一次回车才发送。 */
    [Fact]
    public async Task Argument_Selection_Fills_Command_And_Second_Enter_Sends()
    {
        using var chat = await CreateChat();

        TuiKeys.Type(chat, "/model");
        TuiKeys.Press(chat, ConsoleKey.Enter);

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("Provider/model", frame);

        TuiKeys.Press(chat, ConsoleKey.Enter);

        frame = TuiFrame.Text(chat, 100, 30);
        // 候选 = 声明 ∪ models.dev 目录, 排序后首个 id 随目录变化, 这里只校验"回填成完整命令"这件事。
        Assert.Matches(@"> /model deepseek-official/\S+", frame);
        Assert.DoesNotContain("Provider/model", frame);

        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => !TuiFrame.Text(chat, 100, 30).Contains("> /model"));

        frame = TuiFrame.Text(chat, 100, 30);
        Assert.DoesNotContain("> /model", frame);
    }

    /** 参数面板: 进入参数阶段即列出参数含义与必填标记; 自由文本参数无候选也不画空浮层。 */
    [Fact]
    public async Task Argument_Panel_Lists_Parameter_Meanings()
    {
        using var chat = await CreateChat((_, commands) => commands.Register(new CommandDefinition
        {
            Name = "provdemo",
            Description = "Demo provider command",
            ArgumentSchemas =
            [
                new CommandArgumentSchema("name", "text", "Provider name", Required: true),
                new CommandArgumentSchema("base-url", "text", "Base URL", Flag: "--base-url", Required: true),
            ],
            Handler = _ => Task.FromResult<CommandResult>(new CommandResult.Success()),
        }));

        TuiKeys.Type(chat, "/provdemo");
        TuiKeys.Press(chat, ConsoleKey.Enter);

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("Provider name", frame);
        Assert.Contains("Base URL", frame);
        Assert.Contains("(必填)", frame);
        Assert.Contains("> name", frame);
        Assert.DoesNotContain("(空)", frame);

        TuiKeys.Type(chat, "kilo");
        frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("= kilo", frame);

        TuiKeys.Press(chat, ConsoleKey.Enter);

        // 回车采纳 name 后落到下一条必填参数, 面板继续留在参数阶段。
        frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("> --base-url", frame);
        Assert.Contains("(必填)", frame);

        TuiKeys.Type(chat, "https://example.com");
        TuiKeys.Press(chat, ConsoleKey.Enter);

        // 必填参数全部填完 > 回填完整命令但先不发送(浮层已关)。
        frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("> /provdemo kilo --base-url https://example.com", frame);
        Assert.DoesNotContain("(必填)", frame);

        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => !TuiFrame.Text(chat, 100, 30).Contains("> /provdemo"));

        frame = TuiFrame.Text(chat, 100, 30);
        Assert.DoesNotContain("> /provdemo", frame);
    }

    /** Tab 在所有参数之间循环(含可选), 采纳当前值后前进, 不结束命令也不退回上一级菜单; 文案为"下一个参数"。 */
    [Fact]
    public async Task Tab_Cycles_Through_All_Arguments()
    {
        using var chat = await CreateChat((_, commands) => commands.Register(new CommandDefinition
        {
            Name = "provider",
            Description = "Manage LLM providers",
            Handler = _ => Task.FromResult<CommandResult>(new CommandResult.Success()),
        }));

        TuiKeys.Type(chat, "/provider");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        TuiKeys.Type(chat, "add");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        TuiKeys.Type(chat, "acme");
        TuiKeys.Press(chat, ConsoleKey.Tab);

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("> --base-url", frame);
        Assert.Contains("Tab 下一个参数", frame);

        TuiKeys.Press(chat, ConsoleKey.Tab);
        frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("> --api-key", frame);

        // api-key 留空也能继续走(采纳失败不阻塞), 且可选参数同样在循环里。
        TuiKeys.Press(chat, ConsoleKey.Tab);
        frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("> --type", frame);

        TuiKeys.Press(chat, ConsoleKey.Tab);
        frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("> --model-ids", frame);

        TuiKeys.Press(chat, ConsoleKey.Tab);
        frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("> name", frame);
        Assert.Contains("= acme", frame);
    }

    /** 没有任何匹配时不画空浮层。 */
    [Fact]
    public async Task No_Popup_When_Root_Query_Matches_Nothing()
    {
        using var chat = await CreateChat();

        TuiKeys.Type(chat, "/zzz");

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.DoesNotContain("无匹配", frame);
        Assert.DoesNotContain("(空)", frame);
    }

    /** 数百模型的候选浮层: 标题给出位置/总数, 输入即筛选, PgUp/PgDn 翻页。 */
    [Fact]
    public async Task Model_Menu_Filters_And_Pages_Through_Many_Models()
    {
        SeedModels(400);
        using var chat = await CreateChat();

        TuiKeys.Type(chat, "/model");
        TuiKeys.Press(chat, ConsoleKey.Enter);

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("1/400", frame);

        TuiKeys.Type(chat, "0033");
        frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("1/1", frame);
        Assert.Contains("deepseek-official/model-0033", frame);

        TuiKeys.Press(chat, ConsoleKey.Backspace);
        TuiKeys.Press(chat, ConsoleKey.Backspace);
        TuiKeys.Press(chat, ConsoleKey.Backspace);
        TuiKeys.Press(chat, ConsoleKey.Backspace);
        frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("1/400", frame);

        TuiKeys.Press(chat, ConsoleKey.PageDown);
        frame = TuiFrame.Text(chat, 100, 30);
        var position = Regex.Match(frame, @"(\d+)/400");
        Assert.True(position.Success, "PgDn 后标题应带位置计数");
        Assert.True(int.Parse(position.Groups[1].Value) > 10,
            $"PgDn 应跨过一页(>10), 实际 {position.Groups[1].Value}");
    }

    /** 浮层里 Home/End 跳候选首/尾。 */
    [Fact]
    public async Task Home_End_Jump_Candidates_Inside_Popup()
    {
        SeedModels(400);
        using var chat = await CreateChat();

        TuiKeys.Type(chat, "/model");
        TuiKeys.Press(chat, ConsoleKey.Enter);

        TuiKeys.Press(chat, ConsoleKey.End);
        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("400/400", frame);

        TuiKeys.Press(chat, ConsoleKey.Home);
        frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("1/400", frame);
    }

    /** 命令 + 提示词: 命令结束后提示词作为下一步用户消息进入会话。 */
    [Fact]
    public async Task Command_Followup_Prompt_Becomes_Next_User_Message()
    {
        using var chat = await CreateChat((_, commands) => commands.Register(new CommandDefinition
        {
            Name = "cmddemo",
            Description = "Command with prompt",
            AcceptsPrompt = true,
            Handler = invocation => Task.FromResult<CommandResult>(new CommandResult.Success(
                "cmddemo done",
                FollowupPrompt: invocation.RawInput.Trim())),
        }));

        TuiKeys.Type(chat, "/cmddemo 帮我重构");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => SentUserTexts().Contains("帮我重构"));

        Assert.Contains("帮我重构", SentUserTexts());
    }

    /** 命令失败也照发提示词(当用户写错了)。 */
    [Fact]
    public async Task Failed_Command_Still_Sends_Prompt()
    {
        using var chat = await CreateChat((_, commands) => commands.Register(new CommandDefinition
        {
            Name = "faildemo",
            Description = "Failing command",
            AcceptsPrompt = true,
            Handler = invocation => Task.FromResult<CommandResult>(new CommandResult.Error(
                "faildemo failed",
                invocation.RawInput.Trim())),
        }));

        TuiKeys.Type(chat, "/faildemo 继续做");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => SentUserTexts().Contains("继续做"));

        Assert.Contains("继续做", SentUserTexts());
        Assert.Contains("faildemo failed", TuiFrame.Text(chat, 100, 30));
    }

    /** Ctrl+P: 已输入提示词后唤出"能跟提示词"的命令选单, 选中后命令落到首 token、原文本成为提示词。 */
    [Fact]
    public async Task CtrlP_Prepends_Selected_Command_To_Typed_Prompt()
    {
        using var chat = await CreateChat((_, commands) =>
        {
            commands.Register(new CommandDefinition
            {
                Name = "promptdemo",
                Description = "Prompt-accepting command",
                AcceptsPrompt = true,
                ArgumentSchemas = [new CommandArgumentSchema("name", "select", "Pick one", Choices: ["alpha", "beta"])],
                Handler = _ => Task.FromResult<CommandResult>(new CommandResult.Success()),
            });
            commands.Register(new CommandDefinition
            {
                Name = "argdemo",
                Description = "Argument-taking command without prompt support",
                ArgumentSchemas = [new CommandArgumentSchema("value", "text", "Value")],
                Handler = _ => Task.FromResult<CommandResult>(new CommandResult.Success()),
            });
        });

        TuiKeys.Type(chat, "帮我重构");
        TuiKeys.PressCtrl(chat, ConsoleKey.P);

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("promptdemo", frame);
        Assert.DoesNotContain("argdemo", frame);

        TuiKeys.Press(chat, ConsoleKey.Enter);
        frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("Pick one", frame);

        TuiKeys.Press(chat, ConsoleKey.Enter);
        frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("> /promptdemo alpha 帮我重构", frame);
        Assert.DoesNotContain("Pick one", frame);
    }

    /** 取消 Ctrl+P 浮层时提示词要回到输入行, 不被吞掉。 */
    [Fact]
    public async Task CtrlP_Escape_Restores_Typed_Prompt()
    {
        using var chat = await CreateChat((_, commands) => commands.Register(new CommandDefinition
        {
            Name = "promptdemo",
            Description = "Prompt-accepting command",
            AcceptsPrompt = true,
            Handler = _ => Task.FromResult<CommandResult>(new CommandResult.Success()),
        }));

        TuiKeys.Type(chat, "帮我重构");
        TuiKeys.PressCtrl(chat, ConsoleKey.P);
        TuiKeys.Press(chat, ConsoleKey.Escape);

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("> 帮我重构", frame);
    }

    /** 输入行为空时 Home/End 直达记录头/尾; 有内容时仍作用于输入光标。 */
    [Fact]
    public async Task Home_End_Jump_Transcript_When_Input_Empty()
    {
        var rows = string.Join('\n', Enumerable.Range(1, 40).Select(index => $"row-{index:D2}"));
        using var chat = await CreateChat((_, commands) => commands.Register(new CommandDefinition
        {
            Name = "dump",
            Description = "Dump long output",
            Handler = _ => Task.FromResult<CommandResult>(new CommandResult.Success(rows)),
        }));

        chat.InputPane.Renderer.AppendRaw(string.Join('\n', Enumerable.Range(1, 40).Select(index => $"row-{index:D2}")) + "\n");
        chat.InputPane.Renderer.BumpVersion();
        await SettleAsync(chat, () => TuiFrame.Text(chat, 100, 30).Contains("row-40"));

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("row-40", frame);
        Assert.DoesNotContain("row-01", frame);

        TuiKeys.Press(chat, ConsoleKey.Home);
        frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("row-01", frame);

        TuiKeys.Press(chat, ConsoleKey.End);
        frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("row-40", frame);
    }

    /** 滚轮向上滚动记录(OpenTUI 同款: 每格基础增量 × 加速倍数, 分数累积)。 */
    [Fact]
    public async Task Mouse_Wheel_Scrolls_Transcript()
    {
        const int RowCount = 40;
        var rows = string.Join('\n', Enumerable.Range(1, RowCount).Select(index => $"row-{index:D2}"));
        using var chat = await CreateChat((_, commands) => commands.Register(new CommandDefinition
        {
            Name = "dump",
            Description = "Dump long output",
            Handler = _ => Task.FromResult<CommandResult>(new CommandResult.Success(rows)),
        }));

        chat.InputPane.Renderer.AppendRaw(string.Join('\n', Enumerable.Range(1, RowCount).Select(index => $"row-{index:D2}")) + "\n");
        chat.InputPane.Renderer.BumpVersion();
        await SettleAsync(chat, () => TuiFrame.Text(chat, 100, 30).Contains("row-40"));

        var layout = LayoutEngine.Calculate(100, 30);
        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("row-40", frame);

        // Acceleration depends on wall-clock gaps between notches: under CI load 12 notches stayed at 1x and stopped short of row-01.
        // One notch scrolls at least one line, so one notch per transcript row reaches the top at any speed.
        for (var notch = 0; notch < RowCount; notch++)
            chat.HandleMouseWheel(1f, 20, 10, layout);

        frame = TuiFrame.Text(chat, 100, 30);
        Assert.DoesNotContain("row-40", frame);
        Assert.Contains("row-01", frame);
    }

    /** /provider add 的 name 候选来自 models.dev 目录缓存; 没有适配器的 provider 不出现。 */
    [Fact]
    public async Task Provider_Add_Name_Candidates_Come_From_Catalog_Cache()
    {
        var cache = ProviderCatalog.CacheFile(HarnessHome.Resolve(_homeDir));
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        File.WriteAllText(cache, ProviderCatalogTests.Fixture);

        using var chat = await CreateChat((_, commands) => commands.Register(new CommandDefinition
        {
            Name = "provider",
            Description = "Manage LLM providers",
            Handler = _ => Task.FromResult<CommandResult>(new CommandResult.Success()),
        }));

        TuiKeys.Type(chat, "/provider");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        TuiKeys.Type(chat, "add");
        TuiKeys.Press(chat, ConsoleKey.Enter);

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("Provider name", frame);
        Assert.Contains("zhipuai-coding-plan", frame);
        Assert.DoesNotContain("azure-openai", frame);
    }

    /** 选中目录 provider 后只补 api-key: baseUrl/type/models 已按目录带出。 */
    [Fact]
    public async Task Provider_Add_Catalog_Selection_Prefills_BaseUrl_Type_And_Models()
    {
        var cache = ProviderCatalog.CacheFile(HarnessHome.Resolve(_homeDir));
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        File.WriteAllText(cache, ProviderCatalogTests.Fixture);

        using var chat = await CreateChat((_, commands) => commands.Register(new CommandDefinition
        {
            Name = "provider",
            Description = "Manage LLM providers",
            Handler = _ => Task.FromResult<CommandResult>(new CommandResult.Success()),
        }));

        TuiKeys.Type(chat, "/provider");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        TuiKeys.Type(chat, "add");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        TuiKeys.Type(chat, "zhipu");
        TuiKeys.Press(chat, ConsoleKey.Enter);

        var frame = TuiFrame.Text(chat, 100, 30);
        // name/base-url/type/model-ids 都已由目录预置满足 > 直接落在唯一还需输入的必填 api-key。
        Assert.Contains("> --api-key", frame);
        Assert.Contains("+ --base-url", frame);
        Assert.Contains("https://open.bigmodel.cn/api/coding/paas/v4", frame);
        Assert.Contains("(自动填好)", frame);
        Assert.Contains("(必填)", frame);
        // 模型列表用 <all> 标记代替长串模型名。
        Assert.Contains("<all>", frame);
        Assert.DoesNotContain("glm-5.3", frame);
        Assert.Contains("Tab 下一个参数", frame);
    }

    /** 选中协议族/自定义条目: 视为自定义端点, 只预置 type, provider 名仍要用户填。 */
    [Fact]
    public async Task Provider_Add_Protocol_Entry_Presets_Type_And_Keeps_Name()
    {
        var cache = ProviderCatalog.CacheFile(HarnessHome.Resolve(_homeDir));
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        File.WriteAllText(cache, ProviderCatalogTests.Fixture);

        using var chat = await CreateChat((_, commands) => commands.Register(new CommandDefinition
        {
            Name = "provider",
            Description = "Manage LLM providers",
            Handler = _ => Task.FromResult<CommandResult>(new CommandResult.Success()),
        }));

        TuiKeys.Type(chat, "/provider");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        TuiKeys.Type(chat, "add");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        TuiKeys.Type(chat, "custom(anthropic-messages)");
        TuiKeys.Press(chat, ConsoleKey.Enter);

        var frame = TuiFrame.Text(chat, 100, 30);
        Assert.Contains("> name", frame);
        Assert.Contains("+ --type", frame);
        Assert.Contains("= anthropic", frame);
        Assert.Contains("> /provider add", frame);
    }

    /** 已交给 agent 的用户文本: 计划中的下一轮(未开工时在 inbox)与会话里已落盘的用户消息都算。 */
    private List<string> SentUserTexts()
        => [.. _lastAgent!.Inbox.SnapshotPending()
                .Select(MessageText)
                .Concat(_lastAgent.Session.SnapshotEvents()
                    .Select(sessionEvent => sessionEvent.Data)
                    .OfType<UserMessagePayload>()
                    .Select(payload => MessageText(payload.Message)))];

    /**
     * 斜杠命令是 async void, 测试拿不到完成信号: 轮询到命令的可见效果出现为止。
     * 这些命令都是本地的(菜单/设置), 通常几十毫秒内完成, 比固定 300ms 等待快且不依赖机器速度。
     */
    private static async Task SettleAsync(ChatWindow chat, Func<bool> ready)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            chat.DrainUi();
            if (ready())
                return;
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    private static string MessageText(UserMessage message)
        => string.Concat(message.Content.OfType<TextBlock>().Select(block => block.Text));

    /** 造出 count 个模型的 provider 设置(菜单候选与翻页的规模)。 */
    private void SeedModels(int count)
    {
        Directory.CreateDirectory(_homeDir);
        var models = string.Join('\n', Enumerable.Range(0, count).Select(index =>
            $"      model-{index:0000}:\n        name: model-{index:0000}"));
        File.WriteAllText(Path.Combine(_homeDir, "settings.yaml"),
            "global_default_model: null\nproviders:\n  deepseek-official:\n    type: openai-compatible\n"
            + "    options:\n      baseUrl: http://127.0.0.1:1/v1\n    models:\n" + models + "\n");
    }

    /**
     * 候选必须按时间倒序(最新在前): 浮层默认选中第 0 条, 顺序反了就是从最早一条开始列。
     * IDE 历史默认关闭, 而"IDE 关闭"那条提前返回曾经漏掉排序 —— 这里就走没有 IDE 项的默认配置。
     */
    /** 提供 low/high 两档推理的模型: 推理档位菜单只需要 ResolveModel, 不真的发请求。 */
    private static ScriptedLlmAdapter EffortAdapter() => new("deepseek-official",
        reasoning: new LlmModelReasoningInfo(
        [
            new LlmReasoningEffortInfo(ReasoningEffortId.Create("low"), "Low"),
            new LlmReasoningEffortInfo(ReasoningEffortId.Create("high"), "High"),
        ]));

    [Fact]
    public async Task TimestampCandidates_AreNewestFirst_WithoutIdeHistory()
    {
        using var chat = await CreateChat();

        TuiKeys.Type(chat, "第一条");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => chat.InputPane.TimelineEntries.Count >= 1);
        TuiKeys.Type(chat, "第二条");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => chat.InputPane.TimelineEntries.Count >= 2);

        var entries = chat.InputPane.TimelineEntries;
        var candidates = chat.TimestampCandidates(chat.InputPane);
        Assert.True(candidates.Count >= 2);

        var times = new List<long>(candidates.Count);
        foreach (var candidate in candidates)
        {
            var seq = long.Parse(candidate.Value.TrimStart('#'), CultureInfo.InvariantCulture);
            var entry = Assert.Single(entries, item => item.Seq == seq);
            times.Add(entry.Time);
        }
        for (var index = 1; index < times.Count; index += 1)
            Assert.True(times[index - 1] >= times[index], $"候选第 {index} 条比前一条更新: {times[index - 1]} < {times[index]}");

        // 浮层默认落在首项(= 最新一条)。
        var overlay = new TimelineOverlay();
        overlay.Open(candidates);
        Assert.Equal(candidates[0].Value, overlay.Selected?.Value);
    }

    [Fact]
    public async Task TimestampCandidates_PutHigherSequenceFirstWhenTimestampsTie()
    {
        using var chat = await CreateChat();
        var pane = chat.InputPane;
        var earlier = new SessionEvent
        {
            Type = SessionEventTypes.UserMessage,
            Seq = pane.Agent.Session.Seq,
            Time = pane.Agent.Session.Header.CreatedAt,
            Data = new UserMessagePayload(MessageFactory.CreateUserText("earlier message")),
        };
        pane.ProcessSessionEvent(earlier, replay: true);
        pane.ProcessSessionEvent(earlier with
        {
            Seq = earlier.Seq + 1,
            Data = new UserMessagePayload(MessageFactory.CreateUserText("later message")),
        }, replay: true);

        Assert.Collection(chat.TimestampCandidates(pane),
            candidate => Assert.EndsWith("later message", candidate.Label, StringComparison.Ordinal),
            candidate => Assert.EndsWith("earlier message", candidate.Label, StringComparison.Ordinal));
    }

    /** /timestamp 的 seq 候选显示可读预览(#seq + 消息文本), 而不是只有编号。 */
    [Fact]
    public async Task TimestampCandidates_Show_Readable_Preview()
    {
        using var chat = await CreateChat();

        TuiKeys.Type(chat, "hello jump target");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => chat.TimestampCandidates(chat.InputPane).Count > 0);

        var entry = Assert.Single(chat.TimestampCandidates(chat.InputPane));

        Assert.StartsWith("#", entry.Value, StringComparison.Ordinal);
        Assert.Contains("hello jump target", entry.Label, StringComparison.Ordinal);
    }



    /** 本地斜杠命令抛异常时只在窗格里报错, 不能沿 async void 链让进程退出(`/new` 带相对路径曾直接崩溃)。 */
    [Fact]
    public async Task Failing_Local_Command_Reports_Error_Instead_Of_Crashing()
    {
        using var chat = await CreateChat();

        chat.RunSlashCommand(chat.InputPane, "/new relative-dir");
        await SettleAsync(chat, () => WideFrame(chat).Contains("command failed", StringComparison.Ordinal));

        Assert.Contains("command failed", WideFrame(chat), StringComparison.Ordinal);
    }

    /** `/detach <cmd> [args...]`: 第一段是命令, 其余是参数。 */
    [Fact]
    public void Detach_Target_Splits_Command_And_Arguments()
    {
        var (bareFile, bareArguments) = ChatWindow.DetachTarget("htop");
        Assert.Equal("htop", bareFile);
        Assert.Empty(bareArguments);

        var (file, arguments) = ChatWindow.DetachTarget("sh  -c true");
        Assert.Equal("sh", file);
        Assert.Equal(["-c", "true"], arguments);
    }

    /**
     * fork 出来的会话只带"被选中那条之前"的内容, 并直接切过去: 被分叉那条的原文回到输入区,
     * 用户改完再发 —— 这才是从某条消息分叉的用途。
     */
    [Fact]
    public async Task Forked_Session_ShowsContentBeforeTheMessage_AndPrefillsTheInput()
    {
        var persistence = new JsonlSessionPersistence(Path.Combine(_homeDir, "fork-sessions"));
        using var chat = await CreateChat(
            configure: (ctx, _) => ctx.Provide(ISessionPersistence.ServiceName, persistence),
            persistenceFor: _ => persistence);

        TuiKeys.Type(chat, "kept message");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => chat.TimestampCandidates(chat.InputPane).Count > 0);
        TuiKeys.Type(chat, "message to repost");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => chat.TimestampCandidates(chat.InputPane).Count > 1);
        // 候选按时间倒序(最新在前): 最后发的那条是首项, 不是末项。
        var sourceSeq = long.Parse(chat.TimestampCandidates(chat.InputPane)[0].Value.TrimStart('#'), CultureInfo.InvariantCulture);

        // 直接走命令分发(菜单的多参数面板需要多次 Tab/Enter, 与本用例无关)。
        chat.RunSlashCommand(chat.InputPane, $"/timestamp fork {sourceSeq}");
        await SettleAsync(chat, () => WideFrame(chat).Contains("forked ->", StringComparison.Ordinal));
        var forkId = ExtractForkId(WideFrame(chat));
        Assert.NotNull(forkId);

        // fork 的 header 要带上窗格的工作目录, 否则右栏显示"(无工作目录)"。
        var forkReader = persistence.Open(SessionId.Create(forkId!), SessionAccess.Read);
        Assert.Equal(chat.InputPane.CurrentCwd(), forkReader.Header.Cwd);
        // 种子会话形态: header 标 IsSeeded, 切点=前缀长度, 日志以 session/end-seed 收尾(只复制, 不触发推理)。
        var forkedEvents = forkReader.Read().ToArray();
        Assert.True(forkReader.Header.IsSeeded);
        Assert.Equal(forkedEvents.Length - 1, forkReader.InheritedEventCount);
        Assert.Equal(SessionEventTypes.SessionEndSeed, forkedEvents[^1].Type);
        forkReader.Close();

        // 已经切到新会话: 转录里只有那条消息之前的内容, 被分叉那条回到了输入区。
        Assert.Equal(SessionId.Create(forkId!), chat.InputPane.Agent.Id);
        var frame = WideFrame(chat);
        Assert.Contains("kept message", frame, StringComparison.Ordinal);
        // 转录里没有它, 只有输入区那一行还带着: 出现两次就说明消息仍留在转录里。
        Assert.True(frame.Split("message to repost").Length - 1 == 1, $"input=[{chat.InputPane.Input}]`n{frame}");
        Assert.Equal("message to repost", chat.InputPane.Input);

        // 打开(resume)不许往 fork 里补合成事件: 种子的部分不参与中断收尾。
        var resumedReader = persistence.Open(SessionId.Create(forkId!), SessionAccess.Read);
        Assert.Equal(forkedEvents.Length, resumedReader.Read().Count);
        resumedReader.Close();
    }

    /** 种子里带未闭合 turn / 悬空工具调用时, 打开 fork 也不补"请判断是否重试"这类会被模型当成继续指令的事件。 */
    [Fact]
    public void Seeded_Fork_Does_Not_Get_Repair_Closers()
    {
        var persistence = new JsonlSessionPersistence(Path.Combine(_homeDir, "seeded-fork"));
        var sourceId = SessionId.Create($"session-src-{Guid.NewGuid():N}");
        var source = Session.Create(sourceId, header: new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = sourceId,
            CreatedAt = 1700000000000,
            Cwd = Environment.CurrentDirectory,
            IsSeeded = false,
        });
        source.Append(new TurnStartPayload(1));
        source.Append(new StepStartPayload(1, 1));
        source.Append(new ToolCallPayload(1, 1, ToolCallId.Create("call-pending"), "bash", """{"command":"sleep 1"}"""));
        source.Append(new UserMessagePayload(MessageFactory.CreateUserText("fork 点消息")), new SurfaceOp.Append());

        var forked = SessionFork.Fork(persistence, source, source.Seq, "fork @mid-turn", Environment.CurrentDirectory);
        var reader = persistence.Open(forked, SessionAccess.Read);
        var stored = reader.Read().ToArray();
        reader.Close();

        // 打开 fork = AgentLoop.Resume 的中断收尾逻辑(传入种子切点)。
        var closers = SessionRepair.InterruptedTurnClosers(stored, stored.Length - 1);

        Assert.Empty(closers);
    }


    private static string WideFrame(ChatWindow chat)
    {
        var grid = DrawGrid(chat, 220, 30);
        var lines = new List<string>();
        for (var y = 0; y < grid.Height; y++)
        {
            var chars = new char[grid.Width];
            for (var x = 0; x < grid.Width; x++)
                chars[x] = grid[x, y].Character;
            lines.Add(new string(chars).Replace("\0", ""));
        }
        return string.Join('\n', lines);
    }

    private static string? ExtractForkId(string frame)
    {
        const string marker = "forked -> ";
        var index = frame.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0)
            return null;
        var rest = frame[(index + marker.Length)..];
        var end = rest.IndexOfAny([' ', ',', '\n', '\r', '|', '(', ')', '[']);
        return end < 0 ? rest : rest[..end];
    }

    /** IDE 历史默认不进时间线(timeline=false); 只有开关打开才并进 `/timestamp` 候选。 */
    [Fact]
    public async Task TimestampCandidates_IncludeIdeHistory_OnlyWhenTimelineEnabled()
    {
        var workspace = Path.Combine(_homeDir, "ide-workspace");
        Directory.CreateDirectory(Path.Combine(workspace, ".vscode"));
        var target = Path.Combine(workspace, "app.cs");
        var history = Path.Combine(_homeDir, ".config", "Code", "User", "History", "entry");
        Directory.CreateDirectory(history);
        File.WriteAllText(Path.Combine(history, "old.txt"), "same body");
        File.WriteAllText(Path.Combine(history, "entries.json"), $$"""
            { "version": 1, "resource": "{{new Uri(target).AbsoluteUri}}",
              "entries": [{ "id": "old.txt", "timestamp": 1780000001000 }] }
            """);

        using (var chat = await CreateChat(cwd: workspace, configure: (ctx, _) => RegisterIdeHistory(ctx, timeline: false)))
        {
            TuiKeys.Type(chat, "message for timeline");
            TuiKeys.Press(chat, ConsoleKey.Enter);
            await SettleAsync(chat, () => chat.TimestampCandidates(chat.InputPane).Count > 0);
            Assert.DoesNotContain(chat.TimestampCandidates(chat.InputPane), entry => entry.Value.StartsWith("ide-group|", StringComparison.Ordinal));
        }

        using (var chat = await CreateChat(cwd: workspace, configure: (ctx, _) => RegisterIdeHistory(ctx, timeline: true)))
        {
            TuiKeys.Type(chat, "message for timeline");
            TuiKeys.Press(chat, ConsoleKey.Enter);
            await SettleAsync(chat, () => chat.TimestampCandidates(chat.InputPane).Count > 0);
            var ide = Assert.Single(chat.TimestampCandidates(chat.InputPane), entry => entry.Value.StartsWith("ide-group|", StringComparison.Ordinal));
            Assert.Contains("app.cs", ide.Label, StringComparison.Ordinal);
        }
    }

    /** 真实 IDE 历史服务: VSCode 本地历史从本用例 home 下的合成 store 读出; 工作区门控需要编辑器目录服务。 */
    private void RegisterIdeHistory(Context ctx, bool timeline)
    {
        _ = IdeHistoryTestContext.CreateHistoryContext(ctx);
        _ = new IdeHistoryService(ctx, IdeHistoryRegistry.CreateDefault(_homeDir), IdeHistoryOptions.From(null) with { Timeline = timeline });
    }

    /** §20: 时间线里 IDE 项的值编码(`ide|<provider>|<epoch-ms>|<path>`)可无损解析回条目; 消息项(#seq)不受影响。 */
    [Fact]
    public void IdeTarget_Value_RoundTrips()
    {
        var entry = new IdeHistoryEntry
        {
            Provider = "vscode",
            Path = @"C:\proj dir\app.cs",
            Timestamp = 1780000001000,
            Kind = "User",
            EntryFile = "v1.txt",
        };

        var parsed = ChatWindow.ParseIdeTarget(ChatWindow.IdeTargetValue(entry));

        Assert.Equal(("vscode", 1780000001000L, @"C:\proj dir\app.cs"), parsed);
        Assert.Null(ChatWindow.ParseIdeTarget("#12"));
    }

    [Fact]
    public async Task TimestampHistoryWindow_RevertPreviewsBeforeWriting_ThenConfirmsAndBacksUp()
    {
        var workspace = Path.Combine(_homeDir, "history-workspace");
        var history = Path.Combine(_homeDir, "editor-data", ".config", "Code", "User", "History", "entry");
        Directory.CreateDirectory(Path.Combine(workspace, ".vscode"));
        Directory.CreateDirectory(history);
        var target = Path.Combine(workspace, "app.cs");
        File.WriteAllText(target, "current file");
        File.WriteAllText(Path.Combine(history, "old.txt"), "historical file");
        var timestamp = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds();
        File.WriteAllText(Path.Combine(history, "entries.json"), $$"""
            { "version": 1, "resource": "{{new Uri(target).AbsoluteUri}}",
              "entries": [{ "id": "old.txt", "timestamp": {{timestamp}} }] }
            """);
        using var chat = await CreateChat(cwd: workspace, configure: (ctx, _) =>
        {
            ctx.SetOwn("dshHomePath", _homeDir);
            CreateHistoryContext(ctx);
            new IdeHistoryService(ctx,
                IdeHistoryRegistry.CreateDefault(Path.Combine(_homeDir, "editor-data"), Path.Combine(_homeDir, "no-jb")),
                IdeHistoryOptions.From(null) with { Timeline = true });
        });
        TuiKeys.Type(chat, "message before the history revision");
        TuiKeys.Press(chat, ConsoleKey.Enter);
        await SettleAsync(chat, () => chat.TimestampCandidates(chat.InputPane).Any(candidate => candidate.Value.StartsWith("#", StringComparison.Ordinal)));
        var token = Assert.Single(chat.TimestampCandidates(chat.InputPane), candidate => candidate.Value.StartsWith("ide-group|", StringComparison.Ordinal)).Value;

        chat.RunSlashCommand(chat.InputPane, $"/timestamp revert {token}");
        await SettleAsync(chat, () => WideFrame(chat).Contains("Preview only", StringComparison.Ordinal));
        Assert.Equal("current file", File.ReadAllText(target));
        Assert.Contains("Preview only", WideFrame(chat), StringComparison.Ordinal);

        chat.RunSlashCommand(chat.InputPane, $"/timestamp revert --confirm {token}");
        await SettleAsync(chat, () => File.ReadAllText(target) == "historical file");
        Assert.Equal("historical file", File.ReadAllText(target));
        var backup = Assert.Single(Directory.GetFiles(Path.Combine(_homeDir, "checkpoints", "ide-backups"), "*.original"));
        Assert.Equal("current file", File.ReadAllText(backup));
        Assert.Equal("message before the history revision", chat.InputPane.Input);
    }

    /** `/model` 候选与列表 = 声明 ∪ models.dev 目录: 目录已收录的模型没写进 settings 也要能列出/选中。 */
    [Fact]
    public async Task Model_Candidates_Include_Catalog_Models_Absent_From_Settings()
    {
        const string baseUrl = "https://api.kilo.ai/api/gateway/";
        var catalogIds = ModelsDevCatalog.Embedded.ModelIdsFor("kilo", baseUrl);
        Assert.NotEmpty(catalogIds);
        Directory.CreateDirectory(_homeDir);
        File.WriteAllText(Path.Combine(_homeDir, "settings.yaml"), $"""
            providers:
              kilo:
                type: openai-compatible
                options:
                  baseUrl: {baseUrl}
                  apiKey: sk-test
                models:
                  my-local-model:
                    name: my-local-model
            """);

        using var chat = await CreateChat(
            (ctx, commands) => _ = ModelCommand.Register(ctx, HarnessHome.Resolve(_homeDir)),
            stubModelCommand: false);

        TuiKeys.Type(chat, "/model");
        TuiKeys.Press(chat, ConsoleKey.Tab);

        var menu = chat.InputPane.CommandMenu;
        Assert.NotNull(menu);
        Assert.Equal(CommandMenuState.MenuStage.Argument, menu.Stage);
        Assert.Contains("kilo/my-local-model", menu.Candidates);
        Assert.Contains($"kilo/{catalogIds[0]}", menu.Candidates);
    }

    private async Task<ChatWindow> CreateChat(
        Action<Context, CommandsService>? configure = null,
        string model = "deepseek-v4-flash",
        bool stubModelCommand = true,
        Func<SessionId, ISessionPersistence>? persistenceFor = null,
        string? cwd = null)
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        // 会话里要能落到用户消息: agent loop 需要 systemPrompt 服务(真实宿主由插件提供)。
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var agents = new AgentRegistry(ctx);
        // resume 需要会话持久化后端(真实宿主由插件接线)。
        _ = new AgentLoop(ctx, persistenceFor: persistenceFor);
        var commands = CommandsService.Register(ctx);
        if (stubModelCommand)
            RegisterCommand(commands, "model", "List or switch model");
        RegisterCommand(commands, "mcp", "Manage MCP servers");
        RegisterCommand(commands, "session", "Manage sessions");
        configure?.Invoke(ctx, commands);
        var handle = await agents.Create(new CreateAgentOptions(
            SessionId.Create($"session-{Guid.NewGuid():N}"),
            cwd,
            new AgentOptions("deepseek-official", model)));
        var agent = (AgentLoopAgent)handle.Agent;
        await agent.WhenIdle();
        _lastAgent = agent;
        var home = HarnessHome.Resolve(_homeDir);
        return new ChatWindow(ctx, agent, home);
    }

    private static void RegisterCommand(CommandsService commands, string name, string description)
        => commands.Register(new CommandDefinition
        {
            Name = name,
            Description = description,
            Handler = _ => Task.FromResult<CommandResult>(new CommandResult.Success()),
        });





    private static CellGrid DrawGrid(ChatWindow chat, int width, int height) => TuiFrame.Grid(chat, LayoutEngine.Calculate(width, height), width, height);

    private static string RowText(CellGrid grid, int y, int startX, int width)
    {
        var chars = new char[width];
        for (var x = 0; x < width; x++)
            chars[x] = grid[startX + x, y].Character;
        return new string(chars).Replace("\0", "");
    }

    public void Dispose() => TempTree.Delete(_homeDir);
}





