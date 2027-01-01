using System.IO;
using System.Windows;
using EssMonitor.App.Services;
using EssMonitor.App.ViewModels;
using EssMonitor.App.Views;
using EssMonitor.Infrastructure;
using EssMonitor.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace EssMonitor.App;

public partial class App : Application
{
    private IHost? _host;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // --demo <目录>：自动连接模拟器、启动并逐页截图后退出，用于生成 README 图片和 CI 里验证界面。
        // 加上 --expect-fault：配合模拟器的故障场景，验证保护停机并截图。
        var demoIndex = Array.IndexOf(e.Args, "--demo");
        var demoDirectory = demoIndex >= 0 ? e.Args.ElementAtOrDefault(demoIndex + 1) ?? "screenshots" : null;

        var dataDirectory = demoDirectory is null
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EssMonitor")
            : Path.Combine(Path.GetTempPath(), $"EssMonitor-demo-{Environment.ProcessId}");

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(Path.Combine(dataDirectory, "logs", "ess-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 30)
            .CreateLogger();
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error(args.Exception, "界面未处理异常");
            if (demoDirectory is not null)
            {
                Console.Error.WriteLine(args.Exception);
                return; // 演示模式下让程序直接失败，CI 才能发现问题
            }

            args.Handled = true;
            MessageBox.Show(args.Exception.Message, "出错了", MessageBoxButton.OK, MessageBoxImage.Error);
        };

        _host = Host.CreateDefaultBuilder()
            .UseSerilog()
            .ConfigureServices(services =>
            {
                services.AddSingleton(new SettingsStore(Path.Combine(dataDirectory, "settings.json")));
                services.AddSingleton(new EssRepository(Path.Combine(dataDirectory, "ess.db")));
                services.AddSingleton<EssRecorder>();
                services.AddSingleton<IDialogService, DialogService>();
                services.AddSingleton<CellsViewModel>();
                services.AddSingleton<CanTraceViewModel>();
                services.AddSingleton<ScheduleViewModel>();
                services.AddSingleton<SettingsViewModel>();
                services.AddSingleton<HistoryViewModel>();
                services.AddSingleton<CellAnalysisViewModel>();
                services.AddSingleton<EnergyViewModel>();
                services.AddSingleton<MainViewModel>();
                services.AddSingleton<MainWindow>();
            })
            .Build();

        Theme.Apply(_host.Services.GetRequiredService<SettingsStore>().Load().DarkTheme);
        _host.Services.GetRequiredService<EssRecorder>().Start();
        var window = _host.Services.GetRequiredService<MainWindow>();
        MainWindow = window;
        window.Show();

        if (demoDirectory is not null)
        {
            _ = DemoRunner.RunAsync(window, _host.Services.GetRequiredService<MainViewModel>(),
                _host.Services.GetRequiredService<EssRepository>(), demoDirectory,
                e.Args.Contains("--expect-fault"));
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.CloseAndFlush();
        base.OnExit(e);
    }
}
