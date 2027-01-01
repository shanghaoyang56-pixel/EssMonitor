using System.Runtime.CompilerServices;

namespace EssMonitor.Infrastructure.Tests;

internal static class TestThreads
{
    /// <summary>
    /// NModbus 的收发会阻塞线程。测试把多套模拟器和上位机并行跑在一个进程里，线程池默认只按核数准备线程，
    /// 不够时通信会被拖到超时，造成和被测代码无关的偶发失败。
    /// </summary>
#pragma warning disable CA2255 // 测试程序集里用模块初始化器是合适的
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Initialize() => ThreadPool.SetMinThreads(64, 64);
}
