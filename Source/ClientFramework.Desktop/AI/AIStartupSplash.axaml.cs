using Avalonia.Controls;

namespace Heron.ClientFramework.AI;

/// <summary>The original AI startup visual, driven by actual view readiness.</summary>
internal sealed partial class AIStartupSplash : UserControl
{
    internal AIStartupSplash(string title, Avalonia.Media.IImage? logo)
    {
        InitializeComponent();
        BrandTitle.Text = title;
        BrandLogo.Source = logo;
        BrandLogo.IsVisible = logo != null;
    }

    internal void Start()
    {
        this.FindControl<TextBlock>("AIStartupStatus")!.Text = "正在加载 AI…";
        this.FindControl<ProgressBar>("AIStartupProgress")!.IsVisible = true;
        IsVisible = true;
    }

    internal void Complete() => IsVisible = false;

    internal void Fail()
    {
        this.FindControl<TextBlock>("AIStartupStatus")!.Text = "AI 加载失败";
        this.FindControl<ProgressBar>("AIStartupProgress")!.IsVisible = false;
        IsVisible = true;
    }
}
