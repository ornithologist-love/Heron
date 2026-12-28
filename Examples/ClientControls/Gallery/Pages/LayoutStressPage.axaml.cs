using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;

namespace Heron.ClientControls.Gallery.Pages;

public sealed partial class LayoutStressPage : UserControl
{
    private bool _ready;

    public LayoutStressPage()
    {
        InitializeComponent();
        SplitterGrid.RowDefinitions[0].MinHeight = UpperPane.MinHeight;
        SplitterGrid.RowDefinitions[2].MinHeight = LowerPane.MinHeight;
        _ready = true;
        ActualThemeVariantChanged += (_, _) => UpdatePreviewTheme();
    }

    private void ChangePreview(object? sender, SelectionChangedEventArgs args)
    {
        if (!_ready || (args.Source != ViewportPicker && args.Source != StressScalePicker)) return;
        (StressTheme.MaxWidth, StressTheme.MaxHeight) = ViewportPicker.SelectedIndex switch
        {
            1 => (1024, 640),
            2 => (800, double.PositiveInfinity),
            _ => (double.PositiveInfinity, double.PositiveInfinity)
        };
        var scale = StressScalePicker.SelectedIndex switch { 1 => 1.25, 2 => 1.5, _ => 1.0 };
        StressTransform.LayoutTransform = new ScaleTransform(scale, scale);
    }

    private void ChangeTheme(object? sender, RoutedEventArgs args)
    {
        if (_ready) UpdatePreviewTheme();
    }

    private void UpdatePreviewTheme()
    {
        StressTheme.RequestedThemeVariant = ThemeContrast.IsChecked != true
            ? ThemeVariant.Default
            : ActualThemeVariant == ThemeVariant.Dark ? ThemeVariant.Light : ThemeVariant.Dark;
    }

    private void ResizePreview(object? sender, SizeChangedEventArgs args)
    {
        if (!_ready) return;
        var viewport = args.NewSize;
        ViewportSize.Text = $"可用内容 {viewport.Width:0} × {viewport.Height:0} px";
        var minimumWithTravel = UpperPane.MinHeight + LowerPane.MinHeight + SplitterGrid.RowDefinitions[1].Height.Value + 84;
        SplitterGrid.Height = Math.Max(minimumWithTravel, Math.Floor(viewport.Height * 0.38));
    }

    private void ReflowCards(object? sender, SizeChangedEventArgs args)
    {
        if (!_ready || !args.WidthChanged) return;
        var width = args.NewSize.Width;
        var sideBySide = width >= 570;
        Workspace.ColumnDefinitions[1].Width = sideBySide ? new GridLength(2, GridUnitType.Star) : new GridLength(0);
        Workspace.ColumnSpacing = sideBySide ? 8 : 0;
        Workspace.RowSpacing = sideBySide ? 0 : 8;
        Grid.SetColumn(WorkspaceStatus, sideBySide ? 1 : 0);
        Grid.SetRow(WorkspaceStatus, sideBySide ? 0 : 1);
        var emptyCardsOnRight = width >= 825;
        PressureModules.ColumnDefinitions[1].Width = emptyCardsOnRight ? GridLength.Star : new GridLength(0);
        PressureModules.ColumnSpacing = emptyCardsOnRight ? 10 : 0;
        PressureModules.RowSpacing = emptyCardsOnRight ? 0 : 10;
        Grid.SetColumn(EmptySection, emptyCardsOnRight ? 1 : 0);
        Grid.SetRow(EmptySection, emptyCardsOnRight ? 0 : 1);
        var emptyColumns = emptyCardsOnRight || width < 430 ? 1 : width >= 650 ? 3 : 2;
        if (emptyColumns == EmptyCards.ColumnDefinitions.Count) return;

        EmptyCards.ColumnDefinitions = new ColumnDefinitions(string.Join(",", Enumerable.Repeat("*", emptyColumns)));
        var rows = (EmptyCards.Children.Count + emptyColumns - 1) / emptyColumns;
        EmptyCards.RowDefinitions = new RowDefinitions(string.Join(",", Enumerable.Repeat("Auto", rows)));
        for (var index = 0; index < EmptyCards.Children.Count; index++)
        {
            Grid.SetColumn(EmptyCards.Children[index], index % emptyColumns);
            Grid.SetRow(EmptyCards.Children[index], index / emptyColumns);
        }
    }

    private void ReportPaneSizes(object? sender, SizeChangedEventArgs args)
    {
        if (!_ready) return;
        PaneSizes.Text = $"上 {UpperPane.Bounds.Height:0} px / 下 {LowerPane.Bounds.Height:0} px";
    }

    private void MoveSplitterUp(object? sender, RoutedEventArgs args)
    {
        var combinedHeight = UpperPane.Bounds.Height + LowerPane.Bounds.Height;
        SetPaneWeights(UpperPane.MinHeight, combinedHeight - UpperPane.MinHeight);
    }

    private void MoveSplitterDown(object? sender, RoutedEventArgs args)
    {
        var combinedHeight = UpperPane.Bounds.Height + LowerPane.Bounds.Height;
        SetPaneWeights(combinedHeight - LowerPane.MinHeight, LowerPane.MinHeight);
    }

    private void ResetSplitter(object? sender, RoutedEventArgs args) => SetPaneWeights(2, 3);

    private void SetPaneWeights(double upper, double lower)
    {
        SplitterGrid.RowDefinitions[0].Height = new GridLength(upper, GridUnitType.Star);
        SplitterGrid.RowDefinitions[2].Height = new GridLength(lower, GridUnitType.Star);
    }

    private void RefreshWorkspace(object? sender, RoutedEventArgs args) => WorkspaceRefresh.Text = "刚刚刷新";

    private void ShowGuidance(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string guidance, Parent: StackPanel card } &&
            card.Children.OfType<TextBlock>().FirstOrDefault(text => text.Classes.Contains("textSecondary")) is { } description)
            description.Text = guidance;
    }
}
