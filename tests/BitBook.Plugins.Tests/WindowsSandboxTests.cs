// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using BitBook.Plugins.Host;

namespace BitBook.Plugins.Tests;

/// <summary>
/// The parts of the Windows sandbox (TODO 5.3). What it keeps a plugin from is <see cref="SupervisionTests"/>' business,
/// which runs a real plugin in whichever sandbox the system has.
/// </summary>
public sealed class WindowsSandboxTests
{
    [Theory]
    [InlineData(new[] { @"C:\Program Files\dotnet\dotnet.exe", "exec" }, @"""C:\Program Files\dotnet\dotnet.exe"" ""exec""")]
    [InlineData(new[] { @"D:\a folder\" }, @"""D:\a folder\\""")]              // a backslash before the closing quote is doubled
    [InlineData(new[] { @"say ""hi""", "" }, @"""say \""hi\"""" """"")]
    [InlineData(new[] { @"a\\""b" }, @"""a\\\\\""b""")]
    public void ArgumentsBecomeOneLineThatSplitsBackIntoThem(string[] arguments, string line)
    {
        Assert.Equal(line, WindowsCommandLine.Of(arguments));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(arguments, Split(line));
        }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void APluginsIdentityIsItsOwnAndStaysTheSame()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");
        AppContainerConfinement sandbox = new();
        string one = sandbox.Identity(Launch(@"C:\BitBook\.local\plugins-data\one"))!;
        Assert.StartsWith("S-1-15-2-", one, StringComparison.Ordinal);
        Assert.Equal(one, sandbox.Identity(Launch(@"c:\bitbook\.local\plugins-data\one\")));
        Assert.NotEqual(one, sandbox.Identity(Launch(@"C:\BitBook\.local\plugins-data\two")));
        Assert.NotEqual(one, sandbox.Identity(Launch(@"D:\BitBook\.local\plugins-data\one")));

        static PluginLaunch Launch(string data) => new(@"C:\dotnet\dotnet.exe", @"C:\code", "x.dll", data, @"C:\x.sock");
    }

    [Fact]
    public void WindowsAlwaysHasASandbox()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");
        Assert.True(Confinement.ForThisMachine().Level.Sandboxed);
    }

    /// <summary>Windows' own splitting.</summary>
    private static string[] Split(string line)
    {
        IntPtr list = CommandLineToArgvW("x " + line, out int count);
        Assert.NotEqual(IntPtr.Zero, list);
        try
        {
            return [.. Enumerable.Range(1, count - 1).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(list, i * IntPtr.Size))!)];
        }
        finally
        {
            _ = LocalFree(list);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string line, out int count);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
