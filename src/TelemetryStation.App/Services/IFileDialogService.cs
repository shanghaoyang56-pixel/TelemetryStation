using Microsoft.Win32;

namespace TelemetryStation.App.Services;

/// <summary>
/// 文件对话框抽象。ViewModel 通过它弹窗，而不是直接 new SaveFileDialog，
/// 这样 ViewModel 不依赖具体 UI，也能在测试里替换掉。
/// </summary>
public interface IFileDialogService
{
    /// <summary>弹出保存对话框，返回选择的路径；取消返回 null。</summary>
    string? ShowSaveFile(string title, string filter, string defaultFileName);

    /// <summary>弹出打开对话框，返回选择的路径；取消返回 null。</summary>
    string? ShowOpenFile(string title, string filter, string? initialDirectory = null);
}

public sealed class FileDialogService : IFileDialogService
{
    public string? ShowSaveFile(string title, string filter, string defaultFileName)
    {
        var dialog = new SaveFileDialog
        {
            Title = title,
            Filter = filter,
            FileName = defaultFileName,
            AddExtension = true,
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public string? ShowOpenFile(string title, string filter, string? initialDirectory = null)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = filter, InitialDirectory = initialDirectory ?? "" };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }
}
