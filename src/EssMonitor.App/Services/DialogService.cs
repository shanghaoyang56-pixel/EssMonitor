using System.Windows;
using Microsoft.Win32;

namespace EssMonitor.App.Services;

/// <summary>对话框抽象：ViewModel 不直接依赖具体的 WPF 窗口。</summary>
public interface IDialogService
{
    bool Confirm(string message);

    /// <summary>是 / 否 / 取消，取消返回 null。</summary>
    bool? AskYesNoCancel(string message);

    string? SaveFile(string filter, string defaultFileName);

    string? OpenFile(string filter);
}

public sealed class DialogService : IDialogService
{
    public bool Confirm(string message) =>
        MessageBox.Show(message, "请确认", MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK;

    public bool? AskYesNoCancel(string message) =>
        MessageBox.Show(message, "请确认", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning) switch
        {
            MessageBoxResult.Yes => true,
            MessageBoxResult.No => false,
            _ => null,
        };

    public string? SaveFile(string filter, string defaultFileName)
    {
        var dialog = new SaveFileDialog { Filter = filter, FileName = defaultFileName };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    public string? OpenFile(string filter)
    {
        var dialog = new OpenFileDialog { Filter = filter };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }
}
