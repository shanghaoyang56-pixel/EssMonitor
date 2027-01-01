using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EssMonitor.App.ViewModels;
using EssMonitor.App.Views;
using EssMonitor.Core;
using EssMonitor.Core.Models;
using EssMonitor.Infrastructure.Control;
using EssMonitor.Infrastructure.Storage;

namespace EssMonitor.App.Services;

/// <summary>
/// 演示模式：连上模拟储能柜（默认端口，需要加 --mqtt 1883；不带 --expect-fault 时还要加 --load 60），启动、充放电、逐页截图，然后退出。
/// 任何一步不符合预期都以非 0 退出码结束，可以当作界面冒烟测试。
/// </summary>
public static class DemoRunner
{
    public static async Task RunAsync(MainWindow window, MainViewModel vm, EssRepository repository, string directory, bool expectFault)
    {
        var exitCode = 0;
        try
        {
            Directory.CreateDirectory(directory);
            await SeedHistoryAsync(repository);
            vm.CellSampleInterval = TimeSpan.FromSeconds(1);
            (vm.Settings.MqttEnabled, vm.Settings.MqttInterval) = (true, 1);
            vm.Settings.MeterEnabled = true;
            vm.Settings.SaveCommand.Execute(null);
            if (vm.Settings.HasError)
            {
                throw new InvalidOperationException($"保存设置失败：{vm.Settings.Message}");
            }

            vm.ConnectCommand.Execute(null);
            await WaitAsync(() => vm.StartCommand.CanExecute(null), "连接设备");

            vm.CanTrace.StartRecording(Path.Combine(directory, "can.asc"));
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

            // 负荷 60 kW、要求放电 80 kW：应该被防逆流限住，并且不倒送。
            await WaitAsync(() => vm.DispatchText.Contains("防逆流"), "防逆流限功率");
            await Task.Delay(TimeSpan.FromSeconds(20));
            if (!vm.MeterText.StartsWith("取电", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"防逆流没有生效：{vm.MeterText}");
            }

            Capture(window, Path.Combine(directory, "overview-anti-backflow.png"));
            vm.PowerInput = "-60";
            vm.ApplyPowerCommand.Execute(null);
            await Task.Delay(TimeSpan.FromSeconds(20));

            await vm.History.Last10MinutesCommand.ExecuteAsync(null);
            await WaitAsync(() => vm.UplinkSent > 10, "MQTT 上报");
            await vm.CellAnalysis.AnalyzeCommand.ExecuteAsync("1");
            if (vm.CellAnalysis.Rows.Count == 0)
            {
                throw new InvalidOperationException("没有单体电压记录");
            }

            await vm.Energy.QueryCommand.ExecuteAsync("7");
            if (vm.Energy.Rows.Count < 7)
            {
                throw new InvalidOperationException($"日报表只有 {vm.Energy.Rows.Count} 天");
            }

            await CaptureTabsAsync(window, directory, "",
                ["overview", "cells", "cell-analysis", "alarms", "schedule", "energy", "history", "can", "settings"]);

            // 设置页切到 RS485 串口的样子；只截图，不保存。
            (vm.Settings.PcsUseSerial, vm.Settings.MeterUseSerial) = (true, true);
            vm.Settings.PcsSerial.Parity = System.IO.Ports.Parity.Even;
            await Task.Delay(500);
            Capture(window, Path.Combine(directory, "settings-rs485.png"));
            (vm.Settings.PcsUseSerial, vm.Settings.MeterUseSerial) = (false, false);

            // 运行中断开或关窗口都要先确认；取消后设备继续运行。
            CancelNextDialog(Path.Combine(directory, "confirm-disconnect.png"));
            await vm.DisconnectCommand.ExecuteAsync(null);

            // 再切到浅色主题截一张，顺便验证运行中切换主题。
            vm.ToggleThemeCommand.Execute(null);
            await CaptureTabsAsync(window, directory, "light-", ["overview", "cells"]);

            CancelNextDialog(Path.Combine(directory, "confirm-close.png"));
            window.Close();
            await Task.Delay(500);
            if (!vm.IsConnected || vm.State != StationState.Running || !window.IsVisible)
            {
                throw new InvalidOperationException("取消确认框后，设备或窗口没有保持原状");
            }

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

    /// <summary>写入前 6 天的模拟运行数据（每分钟一条，按默认计划充放电），让日报表有内容可看。</summary>
    private static async Task SeedHistoryAsync(EssRepository repository)
    {
        const double lossFactor = 0.955;
        var plan = PowerSchedule.Default;
        var samples = new List<EssSample>();
        var random = new Random(1);
        double soc = 30, charged = 12_000, discharged = 11_300;
        var start = DateTime.Today.AddDays(-6);
        for (var t = start; t < DateTime.Today; t = t.AddMinutes(1))
        {
            var kw = plan.PowerAt(t.TimeOfDay) * (0.9 + 0.1 * Math.Sin(t.DayOfYear * 1.7));
            kw = (kw > 0 && soc <= 10) || (kw < 0 && soc >= 95) ? 0 : kw;
            var kwh = Math.Abs(kw) / 60;
            (charged, discharged) = kw < 0 ? (charged + kwh, discharged) : (charged, discharged + kwh);
            soc += (kw < 0 ? kwh * lossFactor : -kwh / lossFactor) / PackLayout.RatedEnergyKwh * 100;
            var cell = 3280 + (int)(soc * 0.6);
            samples.Add(new EssSample(t, cell * 0.24, kw * 1000 / (cell * 0.24), soc, kw, kw, cell + 2, cell - 2,
                28 + random.Next(2), 25, "Running", charged, discharged));
        }

        await repository.InitializeAsync();
        await repository.WriteAsync(samples, [], []);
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

    /// <summary>等确认框出现后截图，再按取消关掉。确认框会挡住调用它的代码，所以要提前安排。</summary>
    private static async void CancelNextDialog(string path)
    {
        ConfirmDialog? dialog = null;
        await WaitAsync(() => (dialog = Application.Current.Windows.OfType<ConfirmDialog>().FirstOrDefault(d => d.IsLoaded)) is not null, "确认框");
        await Task.Delay(300);
        Capture(dialog!, path);
        dialog!.Close();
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
        content.UpdateLayout(); // 数据刚刷新、还没重新布局时，直接渲染会缺内容
        var bitmap = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
