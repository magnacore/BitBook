// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Controls;

namespace BitBook.App.Views;

/// <summary>The in-app player (DESIGN.md §7): tells its view model whether it's on screen, for the mini player.</summary>
public sealed partial class MediaPlayerView : UserControl
{
    /// <summary>Creates the view.</summary>
    public MediaPlayerView()
    {
        InitializeComponent();
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (DataContext is ViewModels.MediaViewModel media)
        {
            media.IsOnScreen = true;
        }
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (DataContext is ViewModels.MediaViewModel media)
        {
            media.IsOnScreen = false;
        }
    }
}
