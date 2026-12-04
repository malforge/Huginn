using CommunityToolkit.Mvvm.ComponentModel;

namespace Huginn.ViewModels;

/// <summary>A branch policy type a ready pull request may still wait on, ticked in settings.</summary>
public partial class SelectablePolicy : ObservableObject
{
    public string Name { get; init; } = "";

    [ObservableProperty] private bool _isSelected;
}
