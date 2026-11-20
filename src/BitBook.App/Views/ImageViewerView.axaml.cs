// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Controls;

namespace BitBook.App.Views;

/// <summary>A picture on its own, with zoom (DESIGN.md §7.2).</summary>
public sealed partial class ImageViewerView : UserControl
{
    /// <summary>Creates the view.</summary>
    public ImageViewerView()
    {
        InitializeComponent();
    }
}
