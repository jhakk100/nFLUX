using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;

namespace Flux.Desktop;

public sealed partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            try
            {
                desktop.MainWindow = new MainWindow();
            }
            catch (Exception ex) when (!Program.StartupDiagnostics)
            {
                // Do not reset or overwrite stored data if the workspace cannot be opened.
                desktop.MainWindow = new Window
                {
                    Title = "nflux · 시작 실패", Width = 560, Height = 320,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    Content = new ScrollViewer
                    {
                        Content = new StackPanel
                        {
                            Margin = new Thickness(24), Spacing = 12, Children =
                            {
                                new TextBlock { Text = "워크스페이스를 열 수 없습니다.", FontSize = 22,
                                    FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                                new TextBlock { Text = "저장된 데이터를 초기화하지 않았습니다. 다음 오류를 확인하세요.",
                                    TextWrapping = TextWrapping.Wrap },
                                new SelectableTextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap }
                            }
                        }
                    }
                };
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}
