// SPDX-License-Identifier: GPL-3.0-or-later
using CommunityToolkit.Mvvm.ComponentModel;

namespace BitBook.App.ViewModels;

/// <summary>
/// View model of the main view. Skeleton only: the real shell and navigation arrive in TODO 4.3a.
/// </summary>
public sealed class MainViewModel : ObservableObject
{
    /// <summary>The product name shown in the main view.</summary>
    public string Title { get; } = "BitBook";

    /// <summary>A status line shown under the title.</summary>
    public string Status { get; } = "Pre-release skeleton: nothing to see yet.";
}
