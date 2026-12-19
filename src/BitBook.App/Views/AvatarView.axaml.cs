// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Controls;

namespace BitBook.App.Views;

/// <summary>An avatar: photo or initials (DESIGN.md §6, TODO 5.18).</summary>
public sealed partial class AvatarView : UserControl
{
    /// <summary>Creates the view.</summary>
    public AvatarView()
    {
        InitializeComponent();
    }
}
