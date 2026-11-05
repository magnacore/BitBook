// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Controls;

namespace BitBook.App.Views;

/// <summary>The sync sheet (TODO 4.8): connection, friends and when each was last synced, downloads with their source, warnings.</summary>
public sealed partial class SyncView : UserControl
{
    /// <summary>Creates the view.</summary>
    public SyncView()
    {
        InitializeComponent();
    }
}
