using Heron.Pregel.Automation;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
namespace Heron.Pregel.Avalonia.ViewModels;

/// <summary>参数页导航与校验定位。</summary>
public sealed partial class AutomationPageViewModel
{
    public const string GroupTask = "task";
    public const string GroupSchedule = "schedule";
    public const string GroupOptions = "options";


    /// <summary>需要滚动定位到的分组；视图处理后清空。</summary>
    [ObservableProperty] private string? _settingsFocusGroup;

    /// <summary>审核视图下，设置只在用户点“查看任务设置”时出现（沿用原规则）。</summary>
    private bool SettingsAllowed => HasEditor && (!HasSelectedReview || ShowReviewSettings);

    /// <summary>参数标签是否显示任务编辑器。</summary>
    public bool ShowSettingsDocked => HasEditor && IsParametersTab;

    /// <summary>任务编辑器是否可见。</summary>
    public bool ShowSettingsCard => SettingsAllowed;

    /// <summary>规则 ID → 分组。未知的模板规则归到“参数”，那里是模板自己的字段。</summary>
    internal static string GroupOf(AutomationRuleViolation violation) => violation.RuleId switch
    {
        AutomationRules.NameRequired or AutomationRules.NameDuplicate
            or AutomationRules.TemplateMissing => GroupTask,
        AutomationRules.TimeInvalid or AutomationRules.TriggersInvalid or AutomationRules.TriggerDuplicate or AutomationRules.SameTimeSharedResource => GroupSchedule,
        _ => GroupOptions
    };

    /// <summary>选中任务或更换编辑器时，重置定位并选择初始标签。</summary>
    private void ApplySettingsRuleOnSelect()
    {
        SettingsFocusGroup = null;
        SelectInitialPage();
    }

    /// <summary>保存失败时打开参数页并定位到首个错误。</summary>
    private void FocusSettingsAfterFailedSave()
    {
        PageTabIndex = 0;
        if (Editor?.Violations.Any(v => v.IsError) == true) ExpandToFirstError();
    }

    /// <summary>手动执行后切换到运行标签。</summary>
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
