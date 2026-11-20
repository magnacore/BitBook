// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Controls;

namespace BitBook.App.Views;

/// <summary>The consent dialog before a plugin is installed (TODO 4.17).</summary>
public sealed partial class ConsentView : UserControl
{
    /// <summary>Creates the view.</summary>
    public ConsentView()
    {
        InitializeComponent();
    }
}
