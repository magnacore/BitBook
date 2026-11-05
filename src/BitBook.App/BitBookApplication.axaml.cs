// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using BitBook.App.Services;
using BitBook.App.Theme;
using BitBook.App.ViewModels;
using BitBook.App.Views;

namespace BitBook.App;

/// <summary>
/// The BitBook Avalonia application. It supports both a desktop window lifetime and a single-view lifetime (mobile
/// heads), so every platform head hosts the same UI. The head provides the platform services before it starts the app.
/// </summary>
public sealed partial class BitBookApplication : Application
{
    /// <summary>Makes the platform services; set by the head before the app starts (TODO 4.3b).</summary>
    public static Func<PlatformServices>? CreateServices { get; set; }

    /// <summary>The shell, once the app runs.</summary>
    public ShellViewModel? Shell { get; private set; }

    /// <inheritdoc />
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    /// <inheritdoc />
    public override void OnFrameworkInitializationCompleted()
    {
        if (CreateServices?.Invoke() is { } services)
        {
            Shell = new ShellViewModel(services, new AvaloniaUiThread());
            FollowTheme(Shell);
            services.Daemon.Start();
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.MainWindow = new MainWindow { DataContext = Shell };
                desktop.ShutdownRequested += async (_, _) => await services.Daemon.DisposeAsync().ConfigureAwait(false);
            }
            else if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
            {
                singleView.MainView = new ShellView { DataContext = Shell };
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Applies the theme setting and the OS's mode and contrast, now and whenever either changes.</summary>
    private void FollowTheme(ShellViewModel shell)
    {
        void Apply()
        {
            PlatformColorValues? os = PlatformSettings?.GetColorValues();
            RequestedThemeVariant = ThemeChoice.Variant(shell.ThemeSetting, os?.ThemeVariant ?? PlatformThemeVariant.Light, os?.ContrastPreference ?? ColorContrastPreference.NoPreference);
        }

        Apply();
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.ThemeSetting))
            {
                Apply();
            }
        };
        if (PlatformSettings is { } platform)
        {
            platform.ColorValuesChanged += (_, _) => Apply();
        }
    }
}
