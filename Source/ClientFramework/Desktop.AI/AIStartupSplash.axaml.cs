using Avalonia.Controls;

namespace Heron.ClientFramework.AI;

/// <summary>The original AI startup visual, driven by actual view readiness.</summary>
internal sealed partial class AIStartupSplash : UserControl
{
    private readonly string _title;
    private readonly Avalonia.Media.IImage? _logo;
    private bool _failed;

    internal AIStartupSplash(string title, Avalonia.Media.IImage? logo)
    {
        _title = title;
        _logo = logo;
        InitializeComponent();
        InitializeComponentState();
    }

    private void InitializeComponentState()
    {
        BrandTitle.Text = _title;
        BrandLogo.Source = _logo;
        BrandLogo.IsVisible = _logo != null;
        if (_failed) Fail();
    }

    internal void Start()
    {
        _failed = false;
        this.FindControl<TextBlock>("AIStartupStatus")!.Text = "正在加载 AI…";
        this.FindControl<ProgressBar>("AIStartupProgress")!.IsVisible = true;
        IsVisible = true;
    }

    internal void Complete()
    {
        _failed = false;
        IsVisible = false;
    }

    internal void Fail()
    {
        _failed = true;
        this.FindControl<TextBlock>("AIStartupStatus")!.Text = "AI 加载失败";
        this.FindControl<ProgressBar>("AIStartupProgress")!.IsVisible = false;
        IsVisible = true;
    }
}
