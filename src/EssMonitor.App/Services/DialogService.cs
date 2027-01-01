using System.Windows;
using EssMonitor.App.Views;
using Microsoft.Win32;

namespace EssMonitor.App.Services;

/// <summary>对话框抽象：ViewModel 不直接依赖具体的 WPF 窗口。</summary>
public interface IDialogService
{
    /// <summary>二选一，可以取消。选 yes 返回 true，选 no 返回 false，取消返回 null。</summary>
    bool? Ask(string heading, string detail, string yes, string no);

    string? SaveFile(string filter, string defaultFileName);

    string? OpenFile(string filter);
}

public sealed class DialogService : IDialogService
{
    public bool? Ask(string heading, string detail, string yes, string no)
    {
        var dialog = new ConfirmDialog(heading, detail, yes, no) { Owner = Application.Current.MainWindow };
        dialog.ShowDialog();
        return dialog.Answer;
    }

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
