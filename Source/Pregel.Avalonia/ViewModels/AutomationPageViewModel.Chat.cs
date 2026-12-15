using Heron.Pregel.Automation;
using Heron.AutomationTenants;
using System.Linq;
using CommunityToolkit.Mvvm.Input;
namespace Heron.Pregel.Avalonia.ViewModels;

public sealed partial class AutomationPageViewModel
{
    private IAutomationSessionNavigation? SessionNavigation => SavedTask is { } task &&
        SelectedRun?.Record.SessionID != null
        ? _host.Tasks.FirstOrDefault(item => item.Task.Id == task.Id)?.Template as IAutomationSessionNavigation : null;
    public bool CanOpenRunSession => SessionNavigation != null;

    [RelayCommand]
    private async System.Threading.Tasks.Task OpenRunSessionAsync()
    {
        if (SessionNavigation is not { } navigation || SelectedRun?.Record.SessionID is not { } id) return;
        try { await navigation.OpenSessionAsync(id); }
        catch (System.Exception e) { ReviewError = e.Message; }
    }

    public bool CanTransferToChat => CanReviewSelected && _host.CanOpenChat &&
        (SelectedRun?.Review?.ChatSession != null || (SavedTask is { } task &&
            _host.Tasks.FirstOrDefault(item => item.Task.Id == task.Id)?.Template is IAutomationReviewTemplate { SupportsChatTransfer: true }));

    [RelayCommand]
    private void TransferToChat()
    {
        if (CanTransferToChat) SubmitReview(AutomationReviewAction.TransferToChat);
    }
}
