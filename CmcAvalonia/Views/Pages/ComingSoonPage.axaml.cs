using Avalonia.Controls;

namespace CmcAvalonia.Views.Pages;

/// <summary>页面契约：页面被切换到前台时调用，用来刷新数据（版本变了、设置变了）。</summary>
public interface ILauncherPage
{
    void OnActivated();
}

/// <summary>占位页：功能还没实现时先给个明确的说明，别让用户以为按钮坏了。</summary>
public partial class ComingSoonPage : UserControl
{
    public ComingSoonPage()
    {
        InitializeComponent();
    }

    public ComingSoonPage(string title, string detail) : this()
    {
        TitleText.Text = title;
        DetailText.Text = detail;
    }
}
