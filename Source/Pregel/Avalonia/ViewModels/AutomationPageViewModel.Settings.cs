using Heron.Pregel.Automation;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
namespace Heron.Pregel.Avalonia.ViewModels;

/// <summary>Parameter page navigation and validation error targeting.</summary>
public sealed partial class AutomationPageViewModel
{
    public const string GroupTask = "task";
    public const string GroupSchedule = "schedule";
    public const string GroupOptions = "options";


    /// <summary>Group to scroll to. Cleared after the view handles the request.</summary>
    [ObservableProperty] private string? _settingsFocusGroup;

    /// <summary>In review mode, show settings only when the user requests them.</summary>
    private bool SettingsAllowed => HasEditor && (!HasSelectedReview || ShowReviewSettings);

    /// <summary>Whether the parameters tab hosts the task editor.</summary>
    public bool ShowSettingsDocked => HasEditor && IsParametersTab;

    /// <summary>Whether the task editor is visible.</summary>
    public bool ShowSettingsCard => SettingsAllowed;

    /// <summary>Map rule IDs to groups. Unknown template rules belong with the template's parameter fields.</summary>
    internal static string GroupOf(AutomationRuleViolation violation) => violation.RuleId switch
    {
        AutomationRules.NameRequired or AutomationRules.NameDuplicate
            or AutomationRules.TemplateMissing => GroupTask,
        AutomationRules.TimeInvalid or AutomationRules.TriggersInvalid or AutomationRules.TriggerDuplicate or AutomationRules.SameTimeSharedResource => GroupSchedule,
        _ => GroupOptions
    };

    /// <summary>Reset navigation and select the initial tab when the task or editor changes.</summary>
    private void ApplySettingsRuleOnSelect()
    {
        SettingsFocusGroup = null;
        SelectInitialPage();
    }

    /// <summary>On save failure, open the parameters page at the first error.</summary>
    private void FocusSettingsAfterFailedSave()
    {
        PageTabIndex = 0;
        if (Editor?.Violations.Any(v => v.IsError) == true) ExpandToFirstError();
    }

    /// <summary>Switch to the run tab after a manual launch.</summary>
    private void ApplySettingsRuleOnRun()
    {
        PageTabIndex = 2;
    }

    private void ExpandToFirstError()
    {
        var first = Editor?.Violations.FirstOrDefault(v => v.IsError);
        if (first != null) SettingsFocusGroup = GroupOf(first.Violation);
    }

    private void NotifySettingsLayout()
    {
        OnPropertyChanged(nameof(ShowEditor));
        OnPropertyChanged(nameof(ShowSettingsDocked));
        OnPropertyChanged(nameof(SettingsColumnWidth));
        OnPropertyChanged(nameof(SettingsSpacingWidth));
        OnPropertyChanged(nameof(ShowSettingsCard));
        RefreshParameterSections();
    }

}
