using System.ComponentModel;
using Dsh.Runtime;
using YamlDotNet.Serialization;

namespace Dsh.Boot;

/** 每轮用户消息注入的日期与客户端上下文提醒。 */
public sealed class LatestReminderSettings
{
    public const string PropName = "latestReminderSettings";

    /** 是否启用每轮最新时间与客户端上下文提醒。 */
    [DefaultValue(true)]
    [YamlMember(Alias = "enabled")]
    public bool Enabled { get; set; } = true;

    /** 默认 IANA 时区标识，例如 Asia/Shanghai；留空按系统本地时区解析。 */
    [YamlMember(Alias = "time_zone")]
    public string? TimeZone { get; set; }

    /** 默认语言标签，例如 zh、en、ja；留空按当前界面语言解析。 */
    [YamlMember(Alias = "language")]
    public string? Language { get; set; }

    /** 默认客户端名称标签，例如 Desktop、TUI、Host 或 Web；留空按请求客户端或启动入口决定。 */
    [YamlMember(Alias = "client")]
    public string? Client { get; set; }

    public void Validate()
    {
        if (!string.IsNullOrWhiteSpace(TimeZone)
            && !TimeZoneInfo.TryFindSystemTimeZoneById(TimeZone.Trim(), out _))
        {
            throw new RuntimeException("INVALID_TIME_ZONE", $"latest_reminder.time_zone is not a valid timezone identifier: {TimeZone}");
        }
    }
}
