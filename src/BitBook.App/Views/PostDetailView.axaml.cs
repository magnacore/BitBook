// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Controls;

namespace BitBook.App.Views;

/// <summary>A post with its comments and reactions; comment, react, and for your own post edit or delete.</summary>
public sealed partial class PostDetailView : UserControl
{
    /// <summary>Creates the view.</summary>
    public PostDetailView()
    {
        InitializeComponent();
    }
}
