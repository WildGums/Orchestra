namespace Orchestra.Examples.Ribbon.Views;

using System;
using System.Windows;
using Catel;

public partial class RibbonView 
{
    [InjectedService]
    private readonly IAboutService _aboutService;

    private void OnSimulateUnhandledExceptionClick(object sender, RoutedEventArgs e)
    {
        // Throw outside a Catel command so the dispatcher receives the unhandled exception.
        throw new InvalidOperationException("Simulated unhandled exception from the ribbon example.");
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
