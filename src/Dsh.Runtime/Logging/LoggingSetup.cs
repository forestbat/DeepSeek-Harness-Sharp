using Microsoft.Extensions.Logging;

namespace Dsh.Runtime.Logging;

/** MEL 日志装配:内存缓冲 + 可选文件/控制台 provider;Context 通过它取得 LoggerFactory 与缓冲。 */
public sealed class LoggingSetup : IDisposable
{
    private readonly FileLogProvider? _file;

    private LoggingSetup(ILoggerFactory factory, InMemoryLogProvider memory, FileLogProvider? file)
    {
        Factory = factory;
        Memory = memory;
        _file = file;
    }

    public ILoggerFactory Factory { get; }

    public InMemoryLogProvider Memory { get; }

    /** 等待当前已入队的文件日志落盘并 flush; 内存缓冲同步写入无需等待。 */
    public Task FlushAsync() => _file?.FlushAsync() ?? Task.CompletedTask;

    public static LoggingSetup Create(LoggingOptions? options = null, string? logDirectory = null, bool allowConsole = false)
    {
        options ??= new LoggingOptions();
        var memory = new InMemoryLogProvider { BufferSize = options.BufferSize };
        var file = options.File && logDirectory is not null ? new FileLogProvider(logDirectory, options) : null;
        var factory = LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(LogLevels.Parse(options.Level));
            builder.AddProvider(memory);
            if (file is not null)
                builder.AddProvider(file);
            if (allowConsole && options.Console)
            {
                builder.AddSimpleConsole(console =>
                {
                    console.SingleLine = true;
                    console.TimestampFormat = "HH:mm:ss ";
                });
            }
        });
        var setup = new LoggingSetup(factory, memory, file);
        if (logDirectory is not null)
            setup.Announce(options, logDirectory);
        return setup;
    }

    private void Announce(LoggingOptions options, string? logDirectory)
        => Factory.CreateLogger("dsh").LogInformation(
            "logging started: level={Level}, buffer={BufferSize}, file={File}, console={Console}",
            LogLevels.Parse(options.Level),
            options.BufferSize,
            logDirectory ?? "off",
            options.Console ? "on" : "off");

    public void Dispose()
    {
        Factory.Dispose();
        // LoggerFactory 不会释放通过 AddProvider 传入的实例, 文件句柄必须在这里显式关掉。
        _file?.Dispose();
    }
}
