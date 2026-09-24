// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Controls;

namespace BitBook.App.Views;

/// <summary>The desktop window that hosts <see cref="MainView"/>.</summary>
public sealed partial class MainWindow : Window
{
    /// <summary>Creates the main window.</summary>
    public MainWindow()
    {
        InitializeComponent();
    }
}
