using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TelemetryStation.App.ViewModels;
using TelemetryStation.App.Views;

namespace TelemetryStation.App.Services;

/// <summary>
/// 演示模式：连上模拟下位机（TCP 9000），走一遍主要功能并截图，然后退出。
/// 任何一步不符合预期都以非 0 退出码结束，可以当作界面冒烟测试。
/// </summary>
public static class DemoRunner
{
    public static async Task RunAsync(MainWindow window, MainViewModel vm, string directory, string? definitionFile)
    {
        var exitCode = 0;
        try
        {
            Directory.CreateDirectory(directory);
            vm.DefinitionFile = definitionFile ?? "";
            await vm.ConnectCommand.ExecuteAsync(null);
            await WaitAsync(() => vm.IsConnected && vm.IsHeartbeatOk, "连接并收到心跳");

            vm.ShowRawFrames = true;
            vm.ToggleCaptureCommand.Execute(null);
            await vm.PayloadOnCommand.ExecuteAsync(null);
            await WaitAsync(() => vm.IsPayloadOn, "载荷打开");

            // 把温度上限调低，触发一次阈值告警。
            vm.MaxTemperatureC = 20;
            vm.ApplyThresholdsCommand.Execute(null);
            await WaitAsync(() => vm.Alarms.Any(a => a.Message.Contains("温度过高")), "阈值告警");
            await Task.Delay(TimeSpan.FromSeconds(20));
            await CaptureAsync(window, directory, "realtime");

            window.DetailTabs.SelectedIndex = 1;
            await CaptureAsync(window, directory, "parameters");
            vm.ToggleCaptureCommand.Execute(null);

            window.DetailTabs.SelectedIndex = 3;
            await CaptureAsync(window, directory, "raw-frames");

            window.Tabs.SelectedIndex = 1;
            await vm.History.Last5MinutesCommand.ExecuteAsync(null);
            await CaptureAsync(window, directory, "history");

            window.Tabs.SelectedIndex = 2;
            await UpdateFirmwareAsync(window, vm, directory);

            window.Tabs.SelectedIndex = 3;
            await CaptureAsync(window, directory, "settings");

            // 切到回放，播放刚才录的数据。
            window.Tabs.SelectedIndex = 0;
            window.DetailTabs.SelectedIndex = 1;
            await vm.DisconnectCommand.ExecuteAsync(null);
            vm.IsReplaySelected = true;
            vm.ReplaySpeed = 5;
            await vm.ConnectCommand.ExecuteAsync(null);
            await WaitAsync(() => vm.ConnectionText.Contains("播放完毕"), "回放结束", 30);
            await CaptureAsync(window, directory, "replay");
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "error.txt"), ex.ToString());
            exitCode = 1;
        }

        // 走正常的关闭流程（断开连接、写完数据库），再带退出码退出。
        Application.Current.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        window.Closed += (_, _) => Application.Current.Shutdown(exitCode);
        window.Close();
    }

    /// <summary>生成一份随机固件走完升级流程，中途截一张带进度的图。</summary>
    private static async Task UpdateFirmwareAsync(MainWindow window, MainViewModel vm, string directory)
    {
        var data = new byte[1024 * 1024];
        new Random(1).NextBytes(data);
        var path = Path.Combine(Path.GetTempPath(), "firmware-2.1.0.bin");
        await File.WriteAllBytesAsync(path, data);
        vm.Firmware.SelectFile(path);
        await vm.Firmware.QueryVersionCommand.ExecuteAsync(null);

        var update = vm.Firmware.StartCommand.ExecuteAsync(null);
        await WaitAsync(() => vm.Firmware.Percent > 5, "升级有进度", 40);
        await CaptureAsync(window, directory, "firmware");
        await update.WaitAsync(TimeSpan.FromSeconds(100));
        if (vm.Firmware.DeviceVersion != "2.1.0")
        {
            throw new InvalidOperationException($"固件升级结果不符：{vm.Firmware.Status}");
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

    private static async Task CaptureAsync(Window window, string directory, string name)
    {
        await Task.Delay(1500); // 等界面刷新
        var content = (FrameworkElement)window.Content;
        var size = new Size(content.ActualWidth + 20, content.ActualHeight + 20);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawRectangle(Brushes.White, null, new Rect(size));
            context.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.None }, null, new Rect(size));
        }

        var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        await using var stream = File.Create(Path.Combine(directory, $"{name}.png"));
        encoder.Save(stream);
    }
}
