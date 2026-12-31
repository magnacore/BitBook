// SPDX-License-Identifier: GPL-3.0-or-later
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using BitBook.Plugins.Host;

namespace BitBook.Plugins.Tests;

/// <summary>TEMPORARY (TODO 5.3): what Windows needs to start a program in an AppContainer. Never merged.</summary>
[SupportedOSPlatform("windows")]
public sealed class SandboxExperiments
{
    [Fact]
    public async Task WhatWindowsNeeds()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");
        CancellationToken ct = TestContext.Current.CancellationToken;
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string cmd = Path.Combine(windows, "System32", "cmd.exe");
        string dotnet = Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", "..", "dotnet.exe");
        dotnet = Path.GetFullPath(dotnet);
        List<string> said = [$"dotnet {dotnet} {File.Exists(dotnet)}"];
        int n = 0;
        foreach (bool registered in new[] { false, true })
        {
            foreach (string env in new[] { "minimal", "+LOCALAPPDATA", "+LOCALAPPDATA+USERPROFILE+PATH", "all" })
            {
                foreach (string[] run in new string[][] { [cmd, "/c", "set"], [dotnet, "--list-runtimes"] })
                {
                    string data = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "exp", $"{n++}")).FullName;
                    string name = $"BitBook.Experiment.{Guid.NewGuid():N}";
                    int hr = registered ? CreateAppContainerProfile(name, name, name, IntPtr.Zero, 0, out _) : 0;
                    SecurityIdentifier sid = WindowsProcess.AppContainerSid(name);
                    DirectoryInfo folder = new(data);
                    DirectorySecurity security = folder.GetAccessControl(AccessControlSections.Access);
                    security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                    folder.SetAccessControl(security);
                    SortedDictionary<string, string> environment = new(StringComparer.OrdinalIgnoreCase) { ["SystemRoot"] = windows, ["TEMP"] = data, ["TMP"] = data };
                    if (env.Contains("LOCALAPPDATA", StringComparison.Ordinal))
                    {
                        environment["LOCALAPPDATA"] = data;
                    }

                    if (env.Contains("PATH", StringComparison.Ordinal))
                    {
                        environment["USERPROFILE"] = data;
                        environment["PATH"] = Path.Combine(windows, "System32");
                    }

                    if (env == "all")
                    {
                        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
                        {
                            environment[(string)e.Key] = (string)e.Value!;
                        }
                    }

                    string label = $"registered={registered} (0x{hr:X}) env={env} {Path.GetFileName(run[0])}";
                    using AnonymousPipeServerStream input = new(PipeDirection.Out, HandleInheritability.Inheritable);
                    using AnonymousPipeServerStream output = new(PipeDirection.In, HandleInheritability.Inheritable);
                    using AnonymousPipeServerStream error = new(PipeDirection.In, HandleInheritability.Inheritable);
                    using WindowsProcess.Job job = new();
                    try
                    {
                        using Process process = WindowsProcess.Start(new WindowsProcess.Launch(
                            run[0], run[1..], environment, data, sid, job, input.ClientSafePipeHandle, output.ClientSafePipeHandle, error.ClientSafePipeHandle));
                        input.DisposeLocalCopyOfClientHandle();
                        output.DisposeLocalCopyOfClientHandle();
                        error.DisposeLocalCopyOfClientHandle();
                        Task<string> text = new StreamReader(output).ReadToEndAsync(ct);
                        Task<string> wrong = new StreamReader(error).ReadToEndAsync(ct);
                        await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(20), ct);
                        string all = (await text).ReplaceLineEndings(" | ");
                        said.Add($"{label}: exit {process.ExitCode}: {(env == "all" && run[0] == cmd ? string.Join(" | ", all.Split(" | ").Where(l => l.StartsWith("LOCALAPP", StringComparison.OrdinalIgnoreCase) || l.StartsWith("T", StringComparison.OrdinalIgnoreCase))) : all)} // {(await wrong).ReplaceLineEndings(" | ")}");
                    }
                    catch (Win32Exception e)
                    {
                        said.Add($"{label}: {e.NativeErrorCode} {e.Message}");
                    }
                    catch (TimeoutException)
                    {
                        said.Add($"{label}: still running after 20 s");
                    }

                    if (registered)
                    {
                        _ = DeleteAppContainerProfile(name);
                    }
                }
            }
        }

        Assert.Fail(string.Join("\n", said));
    }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int CreateAppContainerProfile(string name, string displayName, string description, IntPtr capabilities, int count, out IntPtr sid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int DeleteAppContainerProfile(string name);
}
