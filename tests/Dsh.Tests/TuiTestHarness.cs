using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Tui;
using Dsh.Tui.Services;

namespace Dsh.Tests;

/** Shared helpers for TUI unread-state and draft/queue tests without repeating agent/input setup. */
internal static class TuiTestHarness
{
    public static async Task<AgentLoopAgent> CreateAgentAsync(AgentRegistry agents, CancellationToken cancellationToken)
    {
        var handle = await agents.Create(
            new CreateAgentOptions(
                SessionId.Create($"session-{Guid.NewGuid():N}"),
                null,
                new AgentOptions("deepseek-official", "deepseek-v4-flash")),
            cancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;
        await agent.WhenIdle();
        return agent;
    }

    public static void Type(ChatWindow chat, string text)
    {
        foreach (var character in text)
            chat.HandleKey(new ConsoleKeyInfo(character, ConsoleKey.NoName, false, false, false));
    }

    public static void Press(ChatWindow chat, ConsoleKey key)
        => chat.HandleKey(new ConsoleKeyInfo('\0', key, false, false, false));

    public static void PressCtrl(ChatWindow chat, ConsoleKey key)
        => chat.HandleKey(new ConsoleKeyInfo('\0', key, false, false, true));

    public static string DrawFrame(ChatWindow chat, int width = 120, int height = 40)
    {
        var layout = LayoutEngine.Calculate(width, height);
        var grid = new CellGrid(width, height);
        chat.Draw(grid, layout);
        var lines = new List<string>(grid.Height);
        for (var y = 0; y < grid.Height; y++)
        {
            var chars = new char[grid.Width];
            for (var x = 0; x < grid.Width; x++)
                chars[x] = grid[x, y].Character;
            lines.Add(new string(chars).Replace("\0", ""));
        }
        return string.Join('\n', lines);
    }

    public static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken, Action? pump = null)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            pump?.Invoke();
            if (condition())
                return;
            await Task.Delay(10, cancellationToken);
        }
        Assert.Fail("condition was not met in time");
    }
}
