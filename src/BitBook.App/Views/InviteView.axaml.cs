// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Controls;

namespace BitBook.App.Views;

/// <summary>Your invite as a QR code (the QR panel, DESIGN.md 6), the link to copy, and when it expires.</summary>
public sealed partial class InviteView : UserControl
{
    /// <summary>Creates the view.</summary>
    public InviteView()
    {
        InitializeComponent();
    }
}
