using Heron.Perforce;

namespace Heron.Perforce.Net;

/// <summary>
///     P4.NET 传输的显式接入开关。宿主在启动早期（任何 P4 调用之前）调用
///     <see cref="Activate"/> 可显式配置并持有默认传输；未调用时也默认使用 P4.NET。
/// </summary>
/// <remarks>
///     SDK 实现与传输契约统一位于 Services.P4；引用该项目的宿主携带原生库和许可。
///     托管插件通过宿主共享程序集使用传输，独立进程应引用完整项目并管理退出释放。
/// </remarks>
public static class P4NetTransportHost
{
    /// <summary>创建 P4.NET 传输实例；构造本身不访问网络，连接延迟到第一条命令。</summary>
    public static IP4Transport Create(TimeSpan? commandTimeout = null, int? syncRetryCount = null) =>
        new P4NetTransport
        {
            CommandTimeout = commandTimeout ?? TimeSpan.FromMinutes(30),
            SyncRetryCount = syncRetryCount ?? 3
        };

    /// <summary>创建并设为进程默认传输，返回实例供宿主在退出时释放。</summary>
    public static IP4Transport Activate(TimeSpan? commandTimeout = null, int? syncRetryCount = null)
    {
        var transport = Create(commandTimeout, syncRetryCount);
        P4TransportEnvironment.Use(transport);
        return transport;
    }
}
