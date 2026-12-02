using Avalonia.Controls;

namespace CmcAvalonia.Views.Dialogs;

/// <summary>
/// 独立的「正在加载」小窗。
///
/// 为什么不用页面内覆盖层：WebView2 的原生子窗口永远绘制在 Avalonia 合成层之上，
/// 页内任何 Border/ProgressBar 都盖不住它（实测白屏时露出的就是宿主窗口本身）。
/// 独立窗口是顶层 HWND，才能可靠地盖在原生区域上方。
/// </summary>
public partial class LoadingSplashWindow : Window
{
    public LoadingSplashWindow()
    {
        InitializeComponent();
    }

    public void SetText(string title, string? hint = null)
    {
        TitleText.Text = title;
        if (!string.IsNullOrWhiteSpace(hint)) HintText.Text = hint;
    }
}
