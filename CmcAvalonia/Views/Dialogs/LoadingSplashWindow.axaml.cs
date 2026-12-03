using Avalonia.Controls;

namespace CmcAvalonia.Views.Dialogs;

/// <summary>
/// 独立的「正在加载」小窗。
///
/// 为什么不用页面内覆盖层：WebView2 的原生子窗口永远绘制在 Avalonia 合成层之上，
/// 页内任何 Border/ProgressBar 都盖不住它（实测白屏时露出的就是宿主窗口本身）。
/// 独立窗口是顶层 HWND，才能可靠地盖在原生区域上方。
///
/// 内容：僵尸绕圈动画（<see cref="CmcAvalonia.Views.Controls.ZombieLoader"/>，120×120）+ 标题 + 提示两行。
/// 原来这里是 <c>ProgressBar IsIndeterminate</c>，即一根来回跑的条；换成动画后视觉重心在动画上，
/// 所以标题/提示都改成居中排版，窗口宽度收到 370、高度由 <c>SizeToContent="Height"</c> 撑开，
/// 换文案（可能两行）时不会截断。
/// </summary>
public partial class LoadingSplashWindow : Window
{
    public LoadingSplashWindow()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 更新标题与提示。<paramref name="hint"/> 为空时保留原提示（外部有多处只改标题的调用）。
    /// 每次换文案当作一段新的加载，动画从 3 点钟方向重新起跑。
    /// </summary>
    public void SetText(string title, string? hint = null)
    {
        TitleText.Text = title;
        if (!string.IsNullOrWhiteSpace(hint))
        {
            HintText.Text = hint;
            HintText.IsVisible = true;
        }

        Loader.ResetPhase();
    }
}
