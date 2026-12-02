using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using CmcAvalonia.Core.Data;
using CmcAvalonia.Core.Theming;
using CmcAvalonia.Views;

namespace CmcAvalonia;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // 先读 CMC/theme.json 并写入 Application.Resources，再创建 MainWindow：
            // 这样第一帧就是用户上次选的主题，不会先闪一下默认深色。
            var paths = CmcPaths.Resolve(Environment.GetCommandLineArgs().Skip(1).ToArray());
            ThemeStore.Load(paths).Apply();

            desktop.MainWindow = new MainWindow();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
