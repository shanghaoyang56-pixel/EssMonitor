using System.Windows;
using Wpf.Ui.Controls;

namespace EssMonitor.App.Views;

/// <summary>带两个选项和“取消”的确认框，外观跟随主题。回车选第一个，Esc 或直接关闭都算取消。</summary>
public partial class ConfirmDialog : FluentWindow
{
    public ConfirmDialog(string heading, string detail, string yes, string no)
    {
        InitializeComponent();
        (Heading.Text, Detail.Text) = (heading, detail);
        (YesButton.Content, NoButton.Content) = (yes, no);
    }

    /// <summary>第一个选项为 true，第二个为 false，取消为 null。</summary>
    public bool? Answer { get; private set; }

    private void OnYes(object sender, RoutedEventArgs e) => Finish(true);

    private void OnNo(object sender, RoutedEventArgs e) => Finish(false);

    private void Finish(bool answer)
    {
        Answer = answer;
        Close();
    }
}
