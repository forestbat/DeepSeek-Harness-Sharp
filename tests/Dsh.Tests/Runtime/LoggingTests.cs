using Dsh.Runtime;
using Dsh.Runtime.Logging;
using Microsoft.Extensions.Logging;

namespace Dsh.Tests.Runtime;

[Collection(SerialProcessCollection.Name)]
public class LoggingTests
{
    [Fact]
    public void LevelFilter_DropsBelowConfiguredMinimum()
    {
        using var setup = LoggingSetup.Create(new LoggingOptions { Level = "warn" });
        var ctx = new Context(setup);
        var logger = ctx.LoggerFor("test");
        logger.Debug("debug");
        logger.Info("info");
        logger.Warn("warn");
        logger.Error("error");
        Assert.Equal(["warn", "error"], ctx.Root.Logger.Buffer.Select(message => message.Text));
    }

    [Fact]
    public void Redaction_MasksApiKeys()
    {
        using var setup = LoggingSetup.Create();
        var ctx = new Context(setup);
        ctx.LoggerFor("test").Info("key %s used", "sk-1234567890abcdef");
        var message = Assert.Single(ctx.Root.Logger.Buffer);
        Assert.DoesNotContain("1234567890abcdef", message.Text);
    }

    [Fact]
    public void Redaction_MasksBearerTokensInExceptions()
    {
        using var setup = LoggingSetup.Create();
        var ctx = new Context(setup);
        ctx.LoggerFor("test").Error("call failed: %s", "Authorization: Bearer abcdef0123456789");
        var message = Assert.Single(ctx.Root.Logger.Buffer);
        Assert.DoesNotContain("abcdef0123456789", message.Text);
    }

    [Fact]
    public void Redaction_MasksGitHubTokens()
    {
        using var setup = LoggingSetup.Create();
        var ctx = new Context(setup);
        // Build intentionally invalid test credentials for the real redaction path.
        var classic = $"ghp_{nameof(Redaction_MasksGitHubTokens)}_0123456789abcdef";
        var fineGrained = $"github_pat_{nameof(Redaction_MasksGitHubTokens)}_0123456789abcdef";
        ctx.LoggerFor("test").Warn("tokens %s and %s", classic, fineGrained);
        var message = Assert.Single(ctx.Root.Logger.Buffer);
        Assert.DoesNotContain("0123456789abcdef", message.Text);
    }

    [Fact]
    public void Logger_FormatsPlaceholdersCompatibility()
    {
        using var setup = LoggingSetup.Create();
        var ctx = new Context(setup);
        ctx.LoggerFor("format").Info("int %d float %f text %s %%", 7L, 1.5, "x");
        var message = Assert.Single(ctx.Root.Logger.Buffer);
        Assert.Equal("int 7 float 1.5 text x %", message.Text);
    }

    [Fact]
    public void Logger_AcceptsExceptionAsFirstArgument()
    {
        using var setup = LoggingSetup.Create();
        var ctx = new Context(setup);
        ctx.LoggerFor("format").Error("%s", new InvalidOperationException("boom"));
        var message = Assert.Single(ctx.Root.Logger.Buffer);
        Assert.Contains("boom", message.Text);
        Assert.Equal(LoggerType.Error, message.Type);
    }

    [Fact]
    public async Task FileLogProvider_WritesAnnouncementAndEntries()
    {
        var directory = CreateScratchDirectory();
        try
        {
            using var setup = LoggingSetup.Create(new LoggingOptions(), directory);
            var ctx = new Context(setup);
            ctx.LoggerFor("test").Info("hello file");
            await setup.FlushAsync();
            var file = Assert.Single(Directory.GetFiles(directory, "dsh-*.log"));
            Assert.Matches($@"^dsh-\d{{8}}-{Environment.ProcessId}-\d+\.log$", Path.GetFileName(file));
            var content = ReadWhileWriting(file);
            Assert.Contains("logging started", content);
            Assert.Contains("test: hello file", content);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /** 同一个 home 里的两个 provider 各自写独立实例文件, 并发写入不会把两边的行拼在一起。 */
    [Fact]
    public async Task FileLogProvider_TwoProvidersWriteDistinctInstanceFiles()
    {
        var directory = CreateScratchDirectory();
        try
        {
            using var first = new FileLogProvider(directory, new LoggingOptions());
            using var second = new FileLogProvider(directory, new LoggingOptions());
            first.CreateLogger("first").LogInformation("from first");
            second.CreateLogger("second").LogInformation("from second");
            await Task.WhenAll(first.FlushAsync(), second.FlushAsync());

            var files = Directory.GetFiles(directory, "dsh-*.log");
            Assert.Equal(2, files.Length);
            var contents = files.Select(ReadWhileWriting).ToArray();
            Assert.Contains(contents, content => content.Contains("from first", StringComparison.Ordinal));
            Assert.Contains(contents, content => content.Contains("from second", StringComparison.Ordinal));
            Assert.All(contents, content =>
            {
                var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                Assert.NotEmpty(lines);
                Assert.All(lines, line => Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} [+-]\d{2}:\d{2} \[[A-Z]+\] ", line));
            });
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task FileLogProvider_RotatesWhenExceedingMaxBytes()
    {
        var directory = CreateScratchDirectory();
        try
        {
            using var setup = LoggingSetup.Create(new LoggingOptions { FileMaxBytes = 256 }, directory);
            var ctx = new Context(setup);
            for (var i = 0; i < 40; i++)
                ctx.LoggerFor("rotate").Info("entry %d", i);
            await setup.FlushAsync();
            var files = Directory.GetFiles(directory, "dsh-*.log");
            Assert.True(files.Length > 1, $"expected rotation, got {string.Join(", ", files)}");
            Assert.Contains(files, path => path.EndsWith(".1.log", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void FileLogProvider_RemovesExpiredFiles()
    {
        var directory = CreateScratchDirectory();
        try
        {
            var expiredShared = Path.Combine(directory, $"dsh-{DateTime.Now.AddDays(-30):yyyyMMdd}.log");
            var expiredInstance = Path.Combine(directory, $"dsh-{DateTime.Now.AddDays(-30):yyyyMMdd}-{Environment.ProcessId}-0.1.log");
            var fresh = Path.Combine(directory, $"dsh-{DateTime.Now:yyyyMMdd}-{Environment.ProcessId}-0.log");
            File.WriteAllText(expiredShared, "old");
            File.WriteAllText(expiredInstance, "old");
            File.WriteAllText(fresh, "new");
            using var provider = new FileLogProvider(directory, new LoggingOptions { KeepDays = 15 });
            Assert.False(File.Exists(expiredShared));
            Assert.False(File.Exists(expiredInstance));
            Assert.True(File.Exists(fresh));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    /** 旧共享日期文件不再被追加; 新 provider 使用自己的 pid-instance 文件。 */
    [Fact]
    public async Task FileLogProvider_LeavesOldSharedFileUntouched()
    {
        var directory = CreateScratchDirectory();
        try
        {
            var shared = Path.Combine(directory, $"dsh-{DateTime.Now:yyyyMMdd}.log");
            File.WriteAllText(shared, "previous run\n");
            using var setup = LoggingSetup.Create(new LoggingOptions(), directory);
            var ctx = new Context(setup);
            ctx.LoggerFor("test").Info("second run");
            await setup.FlushAsync();
            Assert.Equal("previous run\n", File.ReadAllText(shared));
            var fresh = Assert.Single(Directory.GetFiles(directory, "dsh-*.log"), path => path != shared);
            Assert.Contains("second run", ReadWhileWriting(fresh));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void FileLogProvider_DisposeDrainsPendingEntries()
    {
        var directory = CreateScratchDirectory();
        try
        {
            var provider = new FileLogProvider(directory, new LoggingOptions());
            var logger = provider.CreateLogger("drain");
            for (var i = 0; i < 20; i++)
                logger.LogInformation("line {Index}", i);
            provider.Dispose();
            var file = Assert.Single(Directory.GetFiles(directory, "dsh-*.log"));
            var content = ReadWhileWriting(file);
            Assert.Contains("line 19", content);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void ConsoleProvider_RespectsAllowConsoleSwitch()
    {
        var original = Console.Out;
        using var writer = new StringWriter();
        Console.SetOut(writer);
        try
        {
            using (var setup = LoggingSetup.Create(new LoggingOptions { Console = true }, logDirectory: null, allowConsole: true))
                setup.Factory.CreateLogger("console-probe").LogInformation("console-on-marker");
            Assert.Contains("console-on-marker", writer.ToString());

            writer.GetStringBuilder().Clear();
            using (var setup = LoggingSetup.Create(new LoggingOptions { Console = true }, logDirectory: null, allowConsole: false))
                setup.Factory.CreateLogger("console-probe").LogInformation("console-off-marker");
            Assert.DoesNotContain("console-off-marker", writer.ToString());
        }
        finally
        {
            Console.SetOut(original);
        }
    }

    /** provider 还开着写句柄, 读取方必须声明共享写权限(Windows 的共享模式会双向校验)。 */
    private static string ReadWhileWriting(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string CreateScratchDirectory()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "test-scratch", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
