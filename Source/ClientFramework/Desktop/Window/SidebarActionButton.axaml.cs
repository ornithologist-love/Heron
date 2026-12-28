using System;
using System.Threading;
using Avalonia.Controls;
using Heron.ClientFramework.Abstractions;
using Heron.ClientFramework.Infrastructure;

namespace Heron.ClientFramework.Shell;

public partial class SidebarActionButton : Button
{
    public SidebarActionButton() => InitializeComponent();

    protected override Type StyleKeyOverride => typeof(Button);

    protected override async void OnClick()
    {
        if (!IsEnabled || DataContext is not ClientPluginCommand action) return;
        IsEnabled = false;
        try
        {
            await action.Execute(CancellationToken.None);
        }
        catch (Exception error)
        {
            DesktopNotificationService.Instance.Show($"无法打开{action.Title}", error.Message, DesktopNotificationKind.Warning);
        }
        finally { IsEnabled = true; }
    }
}
