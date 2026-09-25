// SPDX-License-Identifier: GPL-3.0-or-later
// V13 spike runner: dotnet run -- <mpv|vlc> <file> [seconds=20] [mpv hwdec | vlc hw on/off]
// Opens a 1600x900 window at (0,0): video underneath, Material-like overlay controls on top.
// After the measurement it exercises pause and seek, prints one JSON line and exits.
using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace V13Spike;

internal interface IPlayerView
{
    string Engine { get; }
    double Position { get; }
    double Duration { get; }
    void TogglePause();
    void Seek(double seconds);
    void SampleEngine();
    void FinalStats();
}

internal sealed class IdleView : Border, IPlayerView
{
    public string Engine => "idle";
    public double Position => 0;
    public double Duration => 0;
    public void TogglePause() { }
    public void Seek(double seconds) { }
    public void SampleEngine() { }
    public void FinalStats() { }
}

internal static class Program
{
    public const int W = 1600, H = 900;

    [STAThread]
    public static int Main(string[] args)
    {
        NativeLibs.Register();
        // conda's libmpv tree needs a newer fontconfig than the system one Skia would load first (V13 finding).
        if (args.Length > 0 && args[0] == "mpv") System.Runtime.InteropServices.NativeLibrary.Load("/opt/anaconda3/envs/bitbook-tools/lib/libfontconfig.so.1");
        string x11 = Environment.GetEnvironmentVariable("V13_X11") ?? "default";
        AppBuilder builder = AppBuilder.Configure<SpikeApp>().UsePlatformDetect();
        if (x11 != "default")
        {
            X11RenderingMode mode = x11 switch { "egl" => X11RenderingMode.Egl, "glx" => X11RenderingMode.Glx, "vulkan" => X11RenderingMode.Vulkan, _ => X11RenderingMode.Software };
            builder = builder.With(new X11PlatformOptions { RenderingMode = new[] { mode } });
        }
        builder.StartWithClassicDesktopLifetime(args);
        return 0;
    }
}

internal sealed class SpikeApp : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        IClassicDesktopStyleApplicationLifetime life = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;
        string[] a = life.Args ?? Array.Empty<string>();
        string engine = a[0], file = a.Length > 1 ? Path.GetFullPath(a[1]) : "";
        int secs = a.Length > 2 ? int.Parse(a[2]) : 20;
        string opt = a.Length > 3 ? a[3] : (engine == "mpv" ? "auto-safe" : "on");
        Metrics metrics = new();
        Control view = engine == "idle" ? new IdleView() : engine == "gl" ? new GlBaseline(metrics) : engine == "mpv"
            ? new MpvView(file, metrics, opt)
            : new VlcView(file, metrics, Program.W, Program.H, Path.Combine(Path.GetTempPath(), "v13-vlc.log"), opt == "on");
        IPlayerView player = (IPlayerView)view;
        metrics.Extra["option"] = opt;
        metrics.Extra["mpv_opts"] = Environment.GetEnvironmentVariable("V13_MPV_OPTS");
        metrics.Extra["continuous"] = Environment.GetEnvironmentVariable("V13_CONT") == "1";
        metrics.Extra["x11_rendering"] = Environment.GetEnvironmentVariable("V13_X11") ?? "default";

        Slider seek = new() { Minimum = 0, Maximum = 1, Width = 900, VerticalAlignment = VerticalAlignment.Center };
        TextBlock time = new() { Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0) };
        Button pause = new() { Content = "Pause", Margin = new Thickness(12, 0) };
        pause.Click += (_, _) => player.TogglePause();
        Border bar = new()
        {
            Background = new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0)),
            CornerRadius = new CornerRadius(16),
            Margin = new Thickness(24),
            Padding = new Thickness(8),
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { pause, seek, time } },
        };
        Border chip = new()
        {
            Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x00, 0x69, 0x6B)),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 6),
            Margin = new Thickness(24),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = new TextBlock { Text = $"V13 · {engine} · overlay", Foreground = Brushes.White, FontSize = 18 },
        };
        ProgressBar spinner = new()
        {
            IsIndeterminate = true, Width = 300, Margin = new Thickness(24),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
        };
        Grid root = new() { Background = Brushes.Black, Children = { view, chip, spinner, bar } };
        Window window = new()
        {
            Width = Program.W, Height = Program.H, CanResize = false, Content = root,
            Position = new PixelPoint(0, 0), Title = "V13 spike", WindowStartupLocation = WindowStartupLocation.Manual,
        };
        life.MainWindow = window;

        DispatcherTimer sampler = new(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) =>
        {
            metrics.Sample();
            player.SampleEngine();
            double d = player.Duration;
            if (d > 0) seek.Value = player.Position / d;
            time.Text = $"{player.Position:0.0} / {d:0.0} s";
        });
        sampler.Start();
        window.Opened += async (_, _) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(secs));
            metrics.Stop();
            sampler.Stop();
            player.FinalStats();
            // Controls: pause must hold the position, and seek must land near the target.
            player.TogglePause();
            await Task.Delay(300);
            double p1 = player.Position;
            await Task.Delay(700);
            double p2 = player.Position;
            player.TogglePause();
            player.Seek(5);
            await Task.Delay(1000);
            double afterSeek = player.Position;
            metrics.Extra["pause_drift_s"] = Math.Round(p2 - p1, 3);
            metrics.Extra["pos_1s_after_seek_to_5s"] = Math.Round(afterSeek, 2);
            Console.WriteLine("V13RESULT " + metrics.Report(engine, file));
            if (view is VlcView v) v.Shutdown();
            life.Shutdown();
        };
        base.OnFrameworkInitializationCompleted();
    }
}
