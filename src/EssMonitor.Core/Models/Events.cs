namespace EssMonitor.Core.Models;

public enum AlarmLevel
{
    /// <summary>一级预警：只提示。</summary>
    Warning = 1,

    /// <summary>二级保护：停机。</summary>
    Critical = 2,
}

/// <summary>告警事件，边沿触发：产生报一次，恢复报一次。</summary>
public sealed record AlarmEvent(
    DateTimeOffset Time,
    string Code,
    AlarmLevel Level,
    string Message,
    bool Recovered = false);

/// <summary>操作记录：启停、功率设定、保护动作等。</summary>
public sealed record OperationLog(DateTimeOffset Time, string Action, string Result);

public enum LinkState
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
}
