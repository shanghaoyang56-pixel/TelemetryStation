using System.ComponentModel;
using System.IO;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using TelemetryStation.App.Services;
using TelemetryStation.App.ViewModels;
using TelemetryStation.App.Views;
using TelemetryStation.Core.Abstractions;
using TelemetryStation.Infrastructure.Services;
using TelemetryStation.Infrastructure.Sources;
using TelemetryStation.Infrastructure.Storage;

namespace TelemetryStation.App;

public partial class App : Application
{
    private IHost? _host;
    private bool _shutdownCompleted;

    /// <summary>数据库和日志放在 %LocalAppData%\TelemetryStation 下。</summary>
    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TelemetryStation");

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.File(Path.Combine(DataDirectory, "logs", "telemetry-.log"), rollingInterval: RollingInterval.Day)
            .CreateLogger();

        var databasePath = Path.Combine(DataDirectory, "telemetry.db");

        _host = Host.CreateDefaultBuilder(e.Args)
            .UseSerilog()
            .ConfigureServices(services =>
            {
                services.AddSingleton(TimeProvider.System);

                // 存储：仓储 + 后台批量写库服务（随主机启动/停止）
                services.AddSingleton<ITelemetryRepository>(_ => new SqliteTelemetryRepository(databasePath));
                services.AddSingleton(new RecorderOptions());
                services.AddSingleton<TelemetryRecorder>();
                services.AddHostedService(sp => sp.GetRequiredService<TelemetryRecorder>());

                services.AddSingleton<AlarmService>();
                services.AddSingleton<TelemetrySourceFactory>();
                services.AddSingleton<IFileDialogService, FileDialogService>();

                services.AddSingleton<HistoryViewModel>();
                services.AddSingleton<MainViewModel>();
                services.AddSingleton<MainWindow>();
            })
            .Build();

        await _host.StartAsync();

        var window = _host.Services.GetRequiredService<MainWindow>();
        window.Closing += OnMainWindowClosing;
        window.Show();
    }

    /// <summary>
    /// 关闭窗口时先取消关闭，断开连接、等后台写库服务把队列写完，再真正关闭。
    /// 直接在 OnExit 里 await 是不可靠的：进程可能在异步代码跑完前就退出，导致最后几百条数据丢失。
    /// </summary>
    private async void OnMainWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_shutdownCompleted || _host is null)
        {
            return;
        }

        e.Cancel = true;
        var window = (Window)sender!;
        window.IsEnabled = false;
        window.Title += "（正在保存数据…）";

        try
        {
            await _host.Services.GetRequiredService<MainViewModel>().DisconnectCommand.ExecuteAsync(null);
            await _host.StopAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "退出时清理失败");
        }
        finally
        {
            _host.Dispose();
            _shutdownCompleted = true;
            window.Close();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Log.CloseAndFlush();
        base.OnExit(e);
    }
}
