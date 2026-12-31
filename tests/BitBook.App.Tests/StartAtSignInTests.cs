// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.Versioning;
using System.Xml.Linq;
using BitBook.App.ViewModels;
using BitBook.Desktop;

namespace BitBook.App.Tests;

/// <summary>Starting BitBook's background service at sign-in (TODO 5.7e): each system's entry, and the switch in Settings.</summary>
public sealed class StartAtSignInTests : IDisposable
{
    private readonly string _folder = Path.Combine(AppContext.BaseDirectory, "sign-in", Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public void OnLinuxItsAnAutostartFileThatSurvivesOddPaths()
    {
        AutostartEntry entry = new(Path.Combine(_folder, "autostart"), "bitbook-daemon");
        StartAtSignIn atSignIn = new(entry, new SignInCommand("/home/a b/50% \"new\"/Bit$Book.AppImage", ["bitbookd", "--folder", @"/data/back\slash"]));
        Assert.False(atSignIn.IsOn);

        atSignIn.Change(true);
        Assert.True(atSignIn.IsOn);
        string[] lines = File.ReadAllLines(Path.Combine(_folder, "autostart", "bitbook-daemon.desktop"));
        Assert.Equal("[Desktop Entry]", lines[0]);

        // Twice escaped, as the Desktop Entry Specification asks: once for the quotes, once for the file.
        Assert.Contains("""Exec="/home/a b/50%% \\"new\\"/Bit\\$Book.AppImage" "bitbookd" "--folder" "/data/back\\\\slash" """.TrimEnd(), lines);
        Assert.Contains("""TryExec=/home/a b/50% "new"/Bit$Book.AppImage""", lines);

        atSignIn.Change(false);
        Assert.False(atSignIn.IsOn);
        Assert.Empty(Directory.GetFiles(Path.Combine(_folder, "autostart")));
        atSignIn.Change(false); // nothing to remove is fine
    }

    [Fact]
    public void OnMacOSItsALaunchAgent()
    {
        StartAtSignIn atSignIn = new(new LaunchAgentEntry(_folder, "org.example.agent"), new SignInCommand("/Applications/Bit & Book.app/Contents/MacOS/bitbookd", ["--folder", "/Users/a/<b>"]));
        atSignIn.Change(true);
        string text = File.ReadAllText(Path.Combine(_folder, "org.example.agent.plist"));
        Assert.StartsWith("<?xml", text, StringComparison.Ordinal);
        XElement agent = XDocument.Parse(text).Root!.Element("dict")!;
        Assert.Equal(["Label", "ProgramArguments", "RunAtLoad", "ProcessType"], agent.Elements("key").Select(k => k.Value));
        Assert.Equal(["/Applications/Bit & Book.app/Contents/MacOS/bitbookd", "--folder", "/Users/a/<b>"], agent.Element("array")!.Elements("string").Select(e => e.Value));
        Assert.Equal("org.example.agent", agent.Element("string")!.Value);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void OnWindowsItsAValueOfTheUsersRunKey()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");
        string key = $@"Software\BitBook tests\{Guid.NewGuid():N}";
        try
        {
            StartAtSignIn atSignIn = new(new RunKeyEntry("BitBook", key), new SignInCommand(@"C:\Users\a b\BitBook.Desktop.exe", [StartAtSignIn.BackgroundArgument, "--folder", @"D:\"]));
            Assert.False(atSignIn.IsOn);
            atSignIn.Change(true);
            Assert.True(atSignIn.IsOn);
            using (Microsoft.Win32.RegistryKey made = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key)!)
            {
                Assert.Equal(@"""C:\Users\a b\BitBook.Desktop.exe"" ""--background"" ""--folder"" ""D:\\""", made.GetValue("BitBook"));
            }

            atSignIn.Change(false);
            Assert.False(atSignIn.IsOn);
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
        }
    }

    /// <summary>A newer AppImage has another name: the entry follows the BitBook that's used, and only if there is one.</summary>
    [Fact]
    public void AnEntryFollowsTheBitBookThatRuns()
    {
        AutostartEntry entry = new(_folder, "bitbook-daemon");
        string file = Path.Combine(_folder, "bitbook-daemon.desktop");
        new StartAtSignIn(entry, new SignInCommand("/opt/new", [])).Refresh();
        Assert.False(File.Exists(file));

        new StartAtSignIn(entry, new SignInCommand("/opt/old", [])).Change(true);
        new StartAtSignIn(entry, new SignInCommand("/opt/new", [])).Refresh();
        Assert.Contains("TryExec=/opt/new", File.ReadAllLines(file));
    }

    [Fact]
    public async Task TheSwitchInSettingsShowsAndChangesIt()
    {
        FakeSignIn computer = new() { IsOn = true };
        SettingsViewModel settings = Settings(new TestRig(signIn: computer));
        await settings.LoadAsync(TestContext.Current.CancellationToken);
        Assert.True(settings.CanStartAtSignIn);
        Assert.True(settings.StartsAtSignIn);

        settings.StartsAtSignIn = false;
        Assert.False(computer.IsOn);

        // It can't be written: the switch goes back, and the page says why.
        computer.Refuses = new UnauthorizedAccessException("the folder is read-only");
        settings.StartsAtSignIn = true;
        Assert.False(settings.StartsAtSignIn);
        Assert.Contains("the folder is read-only", settings.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void APlatformWithoutItShowsNoSwitch()
    {
        Assert.False(Settings(new TestRig()).CanStartAtSignIn);
    }

    private static SettingsViewModel Settings(TestRig rig)
    {
        InlineUiThread ui = new();
        return new SettingsViewModel(rig.Services, ui, new ShellViewModel(rig.Services, ui));
    }
}
