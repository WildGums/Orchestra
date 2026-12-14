namespace Orchestra.Examples.Ribbon.Views;

using System;
using System.Threading.Tasks;
using System.Windows;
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

    protected override void OnViewModelChanged()
    {
        base.OnViewModelChanged();

#pragma warning disable WPF0041
        backstageTabControl.DataContext = ViewModel;
#pragma warning restore WPF0041
    }
}
