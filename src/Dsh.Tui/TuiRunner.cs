using System.Runtime.InteropServices;
using Dsh.Boot;
using Dsh.Workspace;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Tui.Services;
using Dsh.Agent;

namespace Dsh.Tui;

public static class TuiRunner
{
    /** 渲染合并窗口: leading(空闲后首事件立即渲) + trailing(窗口内到点渲最新态), 见阶段 1.4 拍板。 */
    private const int FrameIntervalMs = 10;
    private const int DefaultColumns = 80;
    private const int DefaultRows = 25;

    /** detach 交接时携带"未发送的输入"的变量名: 旧 TUI 写, 新 TUI 读一次后立即清除。 */
    internal const string DetachDraftVariable = "DSH_DETACH_DRAFT";

    /** 空闲时复查会话尺寸的间隔: 终端(尤其 ConPTY)被 resize 不会打断阻塞读, 只能定期醒来对比。 */
    private const int ResizePollMilliseconds = 1000;

    public static async Task<int> Run(
        HarnessApp app,
        string cwd,
        bool gpu = false,
        bool shell = false,
        string? gpuScreenshot = null,
        string? gpuCard = null,
        string? gpuCapturePlan = null,
        string? resumeSessionId = null,
        IWorkspaceHost? localHost = null)
    {
        // 渲染前先声明控制台按 UTF-8 解释: 没有控制台时新建的伪控制台默认取系统 OEM 代码页, 会把画面中文读成乱码。
        ConsoleCodePage.EnsureUtf8();
        HookCrashLog(app);
        var backend = gpu ? TuiGpuBackendParser.Parse(new TuiSettings(app.Home).GpuBackend) : TuiGpuBackend.Auto;
        // 显式指定 CPU 后端时根本不进 GPU 路径, 直接落到终端形态(与 GL 不可用时的回退一致)。
        if (gpu && backend == TuiGpuBackend.Cpu)
            gpu = false;
        if (gpu)
            return RunGpuSync(app, cwd, shell, gpuScreenshot, gpuCard, gpuCapturePlan, backend, resumeSessionId, localHost);

        // 会话在 host 里: 本进程只渲染与转发按键, 终端就是用户的终端。
        using var rawMode = TerminalRawMode.TryEnable(enableMouse: true, emitMouseReports: true);
        var signalGuards = RegisterSignalRestore(rawMode);
        try
        {
            var agents = localHost is null
                ? (ITuiAgents)new LocalTuiAgents(app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!)
                : new RemoteTuiAgents(localHost, app.Ctx);
            var sessions = localHost is null
                ? (ITuiSessions)new LocalTuiSessions(
                    app.Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName)!,
                    app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!,
                    app.Ctx,
                    app.Home)
                : new RemoteTuiSessions(localHost, app.Ctx);
            try
            {
                var (agent, resumeError) = await CreateOrResumeAgentAsync(app, agents, cwd, resumeSessionId);
                if (agent is null)
                {
                    rawMode?.Dispose();
                    await Console.Error.WriteLineAsync(resumeError);
                    return 1;
                }

                if (Console.IsInputRedirected)
                    return await RunNonInteractiveAsync(app, agents, sessions, agent, localHost);

                return await RunInteractiveAsync(app, agents, sessions, agent, shell, localHost is null ? null : new HostTerminalProvider(localHost.Pty), localHost, localSessions: localHost is null);
            }
            finally
            {
                if (sessions is IAsyncDisposable asyncSessions)
                    await asyncSessions.DisposeAsync();
                else if (sessions is IDisposable disposableSessions)
                    disposableSessions.Dispose();
            }
        }
        finally
        {
            if (signalGuards is not null)
                foreach (var guard in signalGuards)
                    guard.Dispose();
        }
    }

    private static async Task<(IAgent? Agent, string? Error)> CreateOrResumeAgentAsync(HarnessApp app, ITuiAgents agents, string cwd, string? resumeSessionId)
    {
        var options = new AgentOptions(app.Provider, app.Model, app.ReasoningEffort is null ? null : ReasoningEffortId.Create(app.ReasoningEffort));
        try
        {
            var agent = resumeSessionId is null
                ? await agents.CreateAsync(cwd, options, CancellationToken.None)
                : await agents.ResumeAsync(SessionId.Create(resumeSessionId), options, CancellationToken.None);
            await agent.WhenIdle();
            return (agent, null);
        }
        catch (Exception error) when (resumeSessionId is not null)
        {
            return (null, $"dsharp: session \"{resumeSessionId}\" cannot be resumed: {error.Message}");
        }
    }

    private static bool _crashLogHooked;

    /**
     * 未处理异常记进会话日志(文件 provider 逐行 Flush, 进程随后就退出也留得下)。
     * TUI 崩在原始模式里时终端上只剩恢复序列, 事后能查的只有这条记录。
     */
    private static void HookCrashLog(HarnessApp app)
    {
        if (_crashLogHooked)
            return;
        _crashLogHooked = true;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var logger = app.Ctx.LoggerFor("tui");
            if (args.ExceptionObject is Exception error)
                logger.Error(error);
            else
                logger.Error("未处理异常, 进程即将退出: %s", Convert.ToString(args.ExceptionObject));
        };
    }

    /** Unix 信号兜底: SIGTERM/SIGHUP/SIGINT 时先恢复终端再退出, 不给宿主留 raw+备用屏幕残骸。 */
    private static List<PosixSignalRegistration>? RegisterSignalRestore(TerminalRawMode? rawMode)
    {
        if (rawMode is null || OperatingSystem.IsWindows())
            return null;
        var guards = new List<PosixSignalRegistration>(3);
        foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGHUP, PosixSignal.SIGINT })
        {
            guards.Add(PosixSignalRegistration.Create(signal, context =>
            {
                context.Cancel = true;
                rawMode.Dispose();
                Environment.Exit(128 + (int)signal);
            }));
        }
        return guards;
    }


    private static async Task<int> RunNonInteractiveAsync(HarnessApp app, ITuiAgents agents, ITuiSessions sessions, IAgent agent, IWorkspaceHost? localHost)
    {
        using var chat = new ChatWindow(app.Ctx, agent, app.Home, app.Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false), new TuiSettings(app.Home), agents, sessions);
        chat.DrainUi();
        var size = GetConsoleSize();
        var layout = LayoutEngine.Calculate(size.Width, size.Height);
        var grid = new CellGrid(size.Width, size.Height);
        chat.Draw(grid, layout);
        var renderer = new AnsiRenderer();
        await Console.Out.WriteAsync(renderer.RenderToBuffer(grid, chat.CursorScreenX, chat.CursorScreenY, forceFull: true));
        await Console.Out.FlushAsync();

        // 会话在宿主里时由宿主落盘: 客户端这一侧既没有它的事件, 也没有写句柄。
        if (localHost is null && app.Ctx.Get<SessionStore>(SessionStore.ServiceName, false) is { } nonInteractiveSessions)
            await nonInteractiveSessions.Flush(agent.Session);
        return 0;
    }

    private static async Task<int> RunInteractiveAsync(HarnessApp app, ITuiAgents agents, ITuiSessions sessions, IAgent agent, bool startShell = false, ITerminalProvider? terminals = null, IWorkspaceHost? terminalHost = null, bool localSessions = false)
    {
        SetConsoleInteractive(true);
        using var inputSource = CreateInputSource(app);
        // 只有字节型输入源才让终端编码修饰键(Shift+Enter 才可能与 Enter 区分); 退出时必须复位。
        var usesModifiedKeyModes = inputSource is { DecodesEscapeSequences: true };
        if (usesModifiedKeyModes)
            await WriteTerminalModesAsync(TerminalInputModes.Enable);
        var renderer = new AnsiRenderer();
        var grid = new CellGrid(DefaultColumns, DefaultRows);
        var forceFull = true;
        using var chat = new ChatWindow(app.Ctx, agent, app.Home, app.Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false), new TuiSettings(app.Home), agents, sessions);
        if (terminals is not null)
            chat.Terminals = terminals;
        if (terminalHost is { } hostForTerminals)
            chat.RemoteTerminals = new HostTerminals(hostForTerminals);
        chat.RegisterPaneTools();
        // 宿主侧的 pane_* 工具要能看到这里的窗格: 目录推上去, 输入拖下来。
        using var panes = PanePublisher.Mount(terminalHost, chat);

        var draft = Environment.GetEnvironmentVariable(DetachDraftVariable);
        if (!string.IsNullOrEmpty(draft))
        {
            Environment.SetEnvironmentVariable(DetachDraftVariable, null);
            chat.SeedDraft(draft);
        }
        if (startShell)
            chat.AddShellPane();
        if (inputSource is not null)
            chat.WakeHook = inputSource.Wake;

        // 终端尺寸变化(尤其 attach/resize 之后)不会打断阻塞读: 定时盯住尺寸, 一变就唤醒主循环重排,
        // 否则画面按旧几何继续绘制(表现为 attach 后输入区下方留一大片空白)。
        using var sizeWatch = new Timer(
            _ =>
            {
                var size = GetConsoleSize();
                if (size.Width != grid.Width || size.Height != grid.Height)
                    chat.WakeHook?.Invoke();
            },
            null,
            ResizePollMilliseconds,
            ResizePollMilliseconds);

        var seenVersion = -1;
        var nextFrameAt = 0L;
        try
        {
            while (!chat.ExitRequested)
            {
                chat.DrainUi();
                chat.ExpireKeySequence();
                var size = GetConsoleSize();
                if (grid.Width != size.Width || grid.Height != size.Height)
                {
                    grid = new CellGrid(size.Width, size.Height);
                    forceFull = true;
                }


                var layout = LayoutEngine.Calculate(size.Width, size.Height);
                if (forceFull || chat.RenderVersion != seenVersion)
                {
                    // trailing 窗口内继续吃输入, 到点渲最新状态
                    if (inputSource is not null && Environment.TickCount64 < nextFrameAt)
                        DrainInputUntil(chat, inputSource, nextFrameAt, layout);
                    chat.Draw(grid, layout);
                    await Console.Out.WriteAsync(renderer.RenderToBuffer(grid, chat.CursorScreenX, chat.CursorScreenY, forceFull));
                    await Console.Out.FlushAsync();
                    if (chat.DetachRequested)
                    {
                        // 常驻会话: 只通知 proxy 离开, 自己接着跑(标记是 OSC, 不会污染画面)。
                        chat.ClearDetachRequest();

                        await Console.Out.FlushAsync();
                    }
                    forceFull = false;
                    seenVersion = chat.RenderVersion;
                    nextFrameAt = Environment.TickCount64 + FrameIntervalMs;
                    // DrainInputUntil 可能已消费唤醒字节, 但对应 UI 动作还没执行;
                    // 若直接落到下面的阻塞 Read, 这次唤醒就丢了, 输出泵的 Invalidate 会被 _wakePending 挡死(shell 输出饿死)。
                    // 先回环顶 DrainUi, 确认无待办再阻塞。
                    continue;
                }

                if (chat.ExitRequested)
                    break;

                if (inputSource is null)
                {
                    chat.HandleKey(Console.ReadKey(true));
                    continue;
                }

                // 用带超时的读而不是无限阻塞: 会话空闲时也要定期醒来看尺寸是否被 attach/resize 改过, 否则画面按旧几何绘制,
                // 表现为"attach 后输入区上方/下方留一大片空白"。超时返回 null 时会回到循环顶重新取尺寸并按需重绘。
                var inputEvent = inputSource.Read(ResizePollMilliseconds);
                if (inputEvent is null)
                {
                    if (inputSource.EndOfStream)
                        break;
                    continue;
                }
                DispatchInput(chat, inputEvent.Value, layout);
            }
        }
        finally
        {
            if (usesModifiedKeyModes)
                await WriteTerminalModesAsync(TerminalInputModes.Disable);
            SetConsoleInteractive(false);
        }

        // 会话在宿主里时由宿主落盘: 客户端这一侧既没有它的事件, 也没有写句柄。
        if (localSessions && app.Ctx.Get<SessionStore>(SessionStore.ServiceName, false) is { } store)
            await store.Flush(agent.Session);
        return 0;
    }

    /** 写终端输入模式序列: 输出被重定向时什么都没得写, 那不是错误。 */
    private static async Task WriteTerminalModesAsync(string sequence)
    {
        try
        {
            if (Console.IsOutputRedirected)
                return;
            await Console.Out.WriteAsync(sequence);
            await Console.Out.FlushAsync();
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void DispatchInput(ChatWindow chat, TerminalInputEvent inputEvent, UiLayout layout)
    {
        if (inputEvent.IsPaste)
        {
            chat.HandlePaste(inputEvent.Paste!);
            return;
        }
        if (inputEvent.IsMouse)
        {
            var mouse = inputEvent.Mouse!.Value;
            if (mouse.IsWheel)
                chat.HandleMouseWheel(mouse.WheelDelta, mouse.X, mouse.Y, layout);
            else if (mouse.IsMove && mouse.Pressed)
                chat.HandleMouseDrag(mouse.X, mouse.Y, layout);
            else if (mouse.IsMove)
                chat.HandleMouseMove(mouse.X, mouse.Y);
            else if (mouse.Pressed)
                chat.HandleMouseClick(mouse.X, mouse.Y, layout);
            else
                chat.HandleMouseRelease(mouse.X, mouse.Y, layout);
            return;
        }
        chat.HandleKey(inputEvent.Key);
    }

    private static void DrainInputUntil(ChatWindow chat, ITerminalInputSource inputSource, long deadline, UiLayout layout)
    {
        while (Environment.TickCount64 < deadline)
        {
            var inputEvent = inputSource.Read((int)(deadline - Environment.TickCount64));
            if (inputEvent is null)
                return;
            DispatchInput(chat, inputEvent.Value, layout);
        }
    }

    /**
     * 输入源选择:
     *   1) Windows 优先读标准输入的原始字节 —— 控制台记录那条路拿不到修饰键编码与括号粘贴标记(见 StandardInputReader);
     *   2) 拿不到原始字节(标准输入被重定向等)时 Windows 退回控制台记录, Unix 用 fd 0 原始读;
     *   3) 都不行时返回 null, 调用方退回 Console.ReadKey(无鼠标)。
     */
    private static ITerminalInputSource? CreateInputSource(HarnessApp app)
    {
        var logger = app.Ctx.LoggerFor("tui");
        if (OperatingSystem.IsWindows())
        {
            if (StandardInputReader.TryOpen(out var reason) is { } raw)
                return raw;
            // 退回记录路径: Shift+Enter 与括号粘贴在这台机器上退化成旧行为, 值得留一条可查的日志。
            logger.Warn($"terminal input: raw stdin unavailable ({reason}); falling back to console records");
            return WindowsConsoleInputReader.TryCreate();
        }

        return new TerminalInputReader();
    }

    private static int RunGpuSync(
        HarnessApp app,
        string cwd,
        bool startShell,
        string? gpuScreenshot = null,
        string? gpuCard = null,
        string? gpuCapturePlan = null,
        TuiGpuBackend backend = TuiGpuBackend.Auto,
        string? resumeSessionId = null,
        IWorkspaceHost? localHost = null)
    {
        // 截图/捕获计划/压测同样是客户端: 会话在宿主里建, 本进程只出帧。
        ITuiAgents agents = localHost is null
            ? new LocalTuiAgents(app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!)
            : new RemoteTuiAgents(localHost, app.Ctx);
        ITuiSessions sessions = localHost is null
            ? new LocalTuiSessions(
                app.Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName)!,
                app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!,
                app.Ctx,
                app.Home)
            : new RemoteTuiSessions(localHost, app.Ctx);
        try
        {
            var (agent, resumeError) = CreateOrResumeAgentAsync(app, agents, cwd, resumeSessionId).GetAwaiter().GetResult();
            if (agent is null)
            {
                Console.Error.WriteLineAsync(resumeError).GetAwaiter().GetResult();
                return 1;
            }

            try
            {
                var preferredCard = GpuCatalog.ApplyProcessSelection(app.Home);
                var atlas = CreateAtlasForTerminal();
                var prewarm = Task.Run(() => atlas.Prewarm());
                using var chat = new ChatWindow(app.Ctx, agent, app.Home, settings: new TuiSettings(app.Home), agents: agents, sessions: sessions);
                chat.RegisterPaneTools();
                // 宿主侧的 pane_* 工具要能看到这里的窗格: 目录推上去, 输入拖下来。
                using var panes = PanePublisher.Mount(localHost, chat);

                using var renderer = new GpuRenderer(chat, atlas, gpuScreenshot, gpuCard, preferredCard, gpuCapturePlan, vsync: GpuCatalog.LoadVsync(app.Home), backend: backend);
                if (startShell)
                    chat.AddShellPane();
                // 进程信号兜底: 裸 TTY(GBM)形态没有窗口关闭事件, 收到信号也要走完正常 Dispose 恢复控制台(KD_TEXT/VT_AUTO/dropMaster)
                var exitSignal = 0;
                var signalGuards = new List<PosixSignalRegistration>(4);
                if (!OperatingSystem.IsWindows())
                {
                    // 信号兜底只持有弱引用: 注册可能比 using(renderer) 活得更久, 避免在已释放对象上调用。
                    var rendererRef = new WeakReference<GpuRenderer>(renderer);
                    // PosixSignal 枚举值是平台中立常量而非 Linux 信号编号, 退出码要用真实编号
                    foreach (var (signal, signo) in new[] { (PosixSignal.SIGTERM, 15), (PosixSignal.SIGHUP, 1), (PosixSignal.SIGINT, 2), (PosixSignal.SIGQUIT, 3) })
                    {
                        signalGuards.Add(PosixSignalRegistration.Create(signal, context =>
                        {
                            context.Cancel = true;
                            exitSignal = signo;
                            if (rendererRef.TryGetTarget(out var running))
                                running.RequestClose();
                        }));
                    }
                }
                try
                {
                    renderer.Run();
                }
                finally
                {
                    foreach (var guard in signalGuards)
                        guard.Dispose();
                }
                try
                {
                    prewarm.GetAwaiter().GetResult();
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"字形预热失败：{error.Message}");
                }
                // 会话在宿主里时由宿主落盘: 客户端这一侧既没有它的事件, 也没有写句柄。
                if (localHost is null && app.Ctx.Get<SessionStore>(SessionStore.ServiceName, false) is { } localStore)
                    localStore.Flush(agent.Session).GetAwaiter().GetResult();
                return exitSignal != 0 ? 128 + exitSignal : 0;
            }
            catch (Exception error)
            {
                return ReturnGpuUnavailable(app, agents, sessions, agent, error.Message);
            }
        }
        finally
        {
            (sessions as IDisposable)?.Dispose();
        }
    }

    private static int ReturnGpuUnavailable(HarnessApp app, ITuiAgents agents, ITuiSessions sessions, IAgent agent, string reason)
    {
        Console.Error.WriteLine($"GPU unavailable: {reason}");
        if (Console.IsInputRedirected)
            return 1;
        using var rawMode = TerminalRawMode.TryEnable(enableMouse: true, emitMouseReports: true);
        return RunInteractiveAsync(app, agents, sessions, agent, terminals: null, localSessions: sessions is LocalTuiSessions).GetAwaiter().GetResult();
    }

    /**
     * GPU 渲染的字号对齐宿主终端格尺寸: 以本机默认图集的格尺寸为基准, 宽/高两个方向各算一个比例, 取较紧者。
     * 终端不支持该查询或输出被重定向时用共享默认图集。用户想改字号就调终端字号, 重启 dsharp 生效。
     */
    internal static GlyphAtlas CreateAtlasForTerminal()
    {
        if (TerminalFontProbe.QueryCellPixelSize() is not { Height: > 0 } cell)
            return GlyphAtlas.Shared;
        var shared = GlyphAtlas.Shared;
        var pt = GlyphAtlas.DefaultFontSizePt * Math.Min(
            cell.Height / (double)shared.GlyphHeight,
            cell.Width / (double)shared.GlyphWidth);
        return Math.Abs(pt - GlyphAtlas.DefaultFontSizePt) < 0.5 ? GlyphAtlas.Shared : new GlyphAtlas(fontSizePt: pt);
    }

    private static void SetConsoleInteractive(bool interactive)
    {
        try
        {
            Console.CursorVisible = !interactive;
            Console.TreatControlCAsInput = interactive;
        }
        catch (IOException)
        {
        }
    }

    private static (int Width, int Height) GetConsoleSize()
    {

        try
        {
            var width = Console.WindowWidth;
            var height = Console.WindowHeight;
            return (width > 0 ? width : DefaultColumns, height > 0 ? height : DefaultRows);
        }
        catch (IOException)
        {
            return (DefaultColumns, DefaultRows);
        }
        catch (ArgumentOutOfRangeException)
        {
            return (DefaultColumns, DefaultRows);
        }
    }
}
