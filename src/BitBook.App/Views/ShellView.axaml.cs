// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Controls;
using BitBook.App.ViewModels;

namespace BitBook.App.Views;

/// <summary>The adaptive shell: tells the view model its width, which picks the size class (DESIGN.md §5).</summary>
public sealed partial class ShellView : UserControl
{
    /// <summary>Creates the view.</summary>
    public ShellView()
    {
        InitializeComponent();
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // Keyboard shortcuts work from the start: keys reach the shell's bindings only through a focused element in it.
        Focus();
    }

    /// <inheritdoc />
    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        base.OnSizeChanged(e);
        (DataContext as ShellViewModel)?.UpdateWidth(e.NewSize.Width);
    }

    /// <inheritdoc />
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        (DataContext as ShellViewModel)?.UpdateWidth(Bounds.Width > 0 ? Bounds.Width : 1024);
    }
}
