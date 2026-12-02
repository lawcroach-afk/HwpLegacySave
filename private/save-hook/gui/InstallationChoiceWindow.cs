using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace HwpSaveHook.Gui;

internal sealed class InstallationChoiceWindow : Window
{
    private readonly ListBox _paths;
    public string? SelectedPath { get; private set; }

    public InstallationChoiceWindow(IReadOnlyList<string> paths)
    {
        Title = "사용할 한글 선택";
        Width = 680;
        MinWidth = 480;
        Height = 310;
        MinHeight = 260;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;

        var layout = new DockPanel { Margin = new Thickness(20) };
        var help = new TextBlock
        {
            Text = "한글이 여러 개 설치되어 있습니다. 앞으로 문서와 바로가기에서 사용할 경로를 고르세요.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        DockPanel.SetDock(help, Dock.Top);
        layout.Children.Add(help);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(buttons);
        var cancel = new Button { Content = "취소", IsCancel = true, MinWidth = 76, Margin = new Thickness(8, 12, 0, 0) };
        var automatic = new Button { Content = "자동 선택", MinWidth = 88, Margin = new Thickness(8, 12, 0, 0),
            ToolTip = "검증된 빌드와 적용 가능한 빌드를 우선합니다." };
        var confirm = new Button { Content = "이 경로 사용", IsEnabled = false, IsDefault = true,
            MinWidth = 100, Margin = new Thickness(8, 12, 0, 0) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(automatic);
        buttons.Children.Add(confirm);

        _paths = new ListBox { ItemsSource = paths };
        System.Windows.Automation.AutomationProperties.SetName(_paths, "설치된 한글 경로");
        ScrollViewer.SetHorizontalScrollBarVisibility(_paths, ScrollBarVisibility.Auto);
        _paths.SelectionChanged += (_, _) => confirm.IsEnabled = _paths.SelectedItem is string;
        confirm.Click += (_, _) =>
        {
            if (_paths.SelectedItem is not string path) return;
            SelectedPath = path;
            DialogResult = true;
        };
        automatic.Click += (_, _) => DialogResult = true;
        layout.Children.Add(_paths);
        Content = layout;
        Loaded += (_, _) => _paths.Focus();
    }
}
