// SPDX-License-Identifier: GPL-3.0-or-later
using System.ComponentModel;
using Avalonia.Controls;
using BitBook.App.ViewModels;

namespace BitBook.App.Views;

/// <summary>
/// The desktop window that hosts the shell (<see cref="ShellView"/>). It goes fullscreen while a video is shown
/// fullscreen (DESIGN.md §7), and back to what it was after.
/// </summary>
public sealed partial class MainWindow : Window
{
    private WindowState _before = WindowState.Normal;
    private MediaHub? _media;

    /// <summary>Creates the main window.</summary>
    public MainWindow()
    {
        InitializeComponent();
    }

    /// <inheritdoc />
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _media?.PropertyChanged -= FollowMedia;
        _media = (DataContext as ShellViewModel)?.Media;
        _media?.PropertyChanged += FollowMedia;
    }

    private void FollowMedia(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MediaHub.Fullscreen) || _media is null)
        {
            return;
        }

        if (_media.Fullscreen is not null && WindowState != WindowState.FullScreen)
        {
            _before = WindowState;
            WindowState = WindowState.FullScreen;
        }
        else if (_media.Fullscreen is null && WindowState == WindowState.FullScreen)
        {
            WindowState = _before;
        }
    }
}
