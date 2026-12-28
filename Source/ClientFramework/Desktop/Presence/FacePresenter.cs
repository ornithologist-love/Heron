using Avalonia.Controls;
using Heron.ClientFramework.Shell;
using Microsoft.Extensions.Logging;

namespace Heron.ClientFramework.Infrastructure;

/// <summary>窗口状态由工作台统一管理。侧栏只在首次打开时创建，关闭时保留会话。</summary>
public sealed class FacePresenter(ILogger<FacePresenter> logger)
{
    private Window? _workBench;
    private Func<Control>? _aiChatFactory;

    public void AttachWorkBench(Window workBench) => _workBench = workBench;
    public bool HasAIChatFace => _aiChatFactory != null;

    public void SetAIChatFactory(Func<Control>? factory)
    {
        _aiChatFactory = factory;
        if (factory == null && _workBench is ShellWindow shell) shell.ReleaseSidePanel();
    }

    public void Apply(AppPresentation presentation)
    {
        if (_workBench == null) return;
        if (presentation.HasFlag(AppPresentation.TearDown))
        {
            SetAIChatFactory(null);
            return;
        }
        if (presentation.HasFlag(AppPresentation.SendToBackground))
        {
            _workBench.Hide();
            return;
        }
        if (presentation.HasFlag(AppPresentation.BringToForeground))
        {
            if (_workBench.WindowState == WindowState.Minimized) _workBench.WindowState = WindowState.Normal;
            if (!_workBench.IsVisible) _workBench.Show();
            _workBench.Activate();
        }
        if (_workBench is not ShellWindow shell) return;
        if (presentation.HasFlag(AppPresentation.ConcealAIChat)) shell.CloseSidePanel();
        if (!presentation.HasFlag(AppPresentation.PresentAIChat)) return;
        if (_aiChatFactory != null) shell.OpenSidePanel(_aiChatFactory);
        else logger.LogWarning("AI panel requested before registration");
    }
}
