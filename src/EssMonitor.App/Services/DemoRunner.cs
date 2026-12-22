using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EssMonitor.App.ViewModels;
using EssMonitor.App.Views;
using EssMonitor.Infrastructure.Control;

namespace EssMonitor.App.Services;

/// <summary>
/// 演示模式：连上模拟储能柜（默认端口），启动、充放电、逐页截图，然后退出。
/// 任何一步不符合预期都以非 0 退出码结束，可以当作界面冒烟测试。
/// </summary>
public static class DemoRunner
{
    public static async Task RunAsync(MainWindow window, MainViewModel vm, string directory, bool expectFault)
    {
        var exitCode = 0;
        try
        {
            Directory.CreateDirectory(directory);
            vm.CellSampleInterval = TimeSpan.FromSeconds(1);
            vm.ConnectCommand.Execute(null);
            await WaitAsync(() => vm.StartCommand.CanExecute(null), "连接设备");

            await vm.StartCommand.ExecuteAsync(null);
            await WaitAsync(() => vm.State == StationState.Running, "启动");

            vm.PowerInput = "80";
            vm.ApplyPowerCommand.Execute(null);
            if (expectFault)
            {
                await WaitAsync(() => vm.State == StationState.Fault, "保护停机", 60);
                await Task.Delay(1500);
                await CaptureTabsAsync(window, directory, "fault-", ["overview", "cells"]);
                window.Tabs.SelectedIndex = 3;
                await Task.Delay(1500);
                Capture(window, Path.Combine(directory, "fault-alarms.png"));
                await vm.ShutdownAsync();
                Application.Current.Shutdown(0);
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(20));
            vm.PowerInput = "-60";
            vm.ApplyPowerCommand.Execute(null);
            await Task.Delay(TimeSpan.FromSeconds(20));

            await vm.History.Last10MinutesCommand.ExecuteAsync(null);
            await vm.CellAnalysis.AnalyzeCommand.ExecuteAsync("1");
            if (vm.CellAnalysis.Rows.Count == 0)
            {
                throw new InvalidOperationException("没有单体电压记录");
            }

            await CaptureTabsAsync(window, directory, "",
                ["overview", "cells", "cell-analysis", "alarms", "schedule", "history", "can", "settings"]);

            await vm.StopCommand.ExecuteAsync(null);
            await WaitAsync(() => vm.State == StationState.Stopped, "停机");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"演示失败：{ex}");
            exitCode = 1;
        }

        await vm.ShutdownAsync();
        Application.Current.Shutdown(exitCode);
    }

    private static async Task CaptureTabsAsync(MainWindow window, string directory, string prefix, string[] names)
    {
        for (var i = 0; i < names.Length; i++)
        {
            window.Tabs.SelectedIndex = i;
            await Task.Delay(1500);
            Capture(window, Path.Combine(directory, $"{prefix}{names[i]}.png"));
        }
    }

    private static async Task WaitAsync(Func<bool> condition, string what, int seconds = 20)
    {
        for (var i = 0; i < seconds * 10; i++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"等待超时：{what}");
    }

    private static void Capture(Window window, string path)
    {
        var content = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
