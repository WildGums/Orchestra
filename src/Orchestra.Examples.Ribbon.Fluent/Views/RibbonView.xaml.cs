namespace Orchestra.Examples.Ribbon.Views;

using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Catel;

public partial class RibbonView 
{
    [InjectedService]
    private readonly IAboutService _aboutService;

    private void OnSimulateUnhandledExceptionClick(object sender, RoutedEventArgs e)
    {
        // BeginInvoke lets the exception escape the dispatcher instead of capturing it in a task.
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(async () =>
        {
            await Task.Delay(100);

            throw new InvalidOperationException("Simulated unhandled exception from the ribbon example.");
        }));
    }

    partial void OnInitializedComponent()
    {
        ribbon.AddAboutButton(_aboutService);
    }

    private void OnLargeDialogClick(object sender, RoutedEventArgs e)
    {
        var closeButton = new Button
        {
            Content = "Close",
            IsCancel = true,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(16),
            MinWidth = 96
        };

        DockPanel.SetDock(closeButton, Dock.Bottom);

        var content = new DockPanel();
        content.Children.Add(closeButton);
        content.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock
            {
                Margin = new Thickness(16),
                Text = string.Join(Environment.NewLine, Enumerable.Range(1, 200).Select(row => $"Content row {row}"))
            }
        });

        var dialog = new Window
        {
            Title = "Large auto-sized dialog",
            Owner = Window.GetWindow(this),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            SizeToContent = SizeToContent.Height,
            Width = 640,
            Content = content
        };

        dialog.SetMaximumHeight();
        dialog.ShowDialog();
    }

    protected override void OnViewModelChanged()
    {
        base.OnViewModelChanged();

#pragma warning disable WPF0041
        backstageTabControl.DataContext = ViewModel;
#pragma warning restore WPF0041
    }
}
