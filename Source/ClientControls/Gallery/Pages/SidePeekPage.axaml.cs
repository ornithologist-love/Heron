using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Heron.ClientControls.Gallery.Pages;

public partial class SidePeekPage : UserControl
{
    private const string ShortContent = "内容和头部操作由调用方提供；关闭按钮、Esc、调宽手柄与滑入滑出由公共组件处理。";

    public SidePeekPage()
    {
        InitializeComponent();
        SampleText.Text = ShortContent;
    }

    private void Open_Click(object? sender, RoutedEventArgs e) => Open(ShortContent);

    private void Busy_Click(object? sender, RoutedEventArgs e)
    {
        DemoPeek.StatusMessage = "正在加载示例内容…";
        DemoPeek.IsBusy = true;
        DemoPeek.Open();
    }

    private void Long_Click(object? sender, RoutedEventArgs e) =>
        Open(string.Join("\n\n", Enumerable.Repeat("长内容示例：缩小窗口时正文滚动，头部与调宽手柄保持可见。", 24)));

    private void Close_Click(object? sender, RoutedEventArgs e) => DemoPeek.Close();

    private void More_Click(object? sender, RoutedEventArgs e) => Feedback.Text = "头部自定义操作被触发。";

    private void Peek_Closed(object? sender, EventArgs e)
    {
        DemoPeek.StatusMessage = null;
        DemoPeek.IsBusy = false;
        Feedback.Text = "浮层已关闭，内容可以在这里释放。";
    }

    private void Open(string content)
    {
        SampleText.Text = content;
        DemoPeek.StatusMessage = null;
        DemoPeek.IsBusy = false;
        DemoPeek.Open();
    }
}
