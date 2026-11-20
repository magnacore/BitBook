// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Daemon.Tests;

/// <summary>What clients are told wrote a record (SPEC §6.1 <c>generator</c>, TODO 4.14).</summary>
public sealed class GeneratorTests
{
    [Theory]
    [InlineData("org.bitbook.samples.reminders/1.0.0", "org.bitbook.samples.reminders/1.0.0")]
    [InlineData("org.example.importer/1.2.0-beta.1+build", "org.example.importer/1.2.0-beta.1+build")]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("org.example/1.0.0\u001b[2J", "")]
    [InlineData("org.example/1.0.0\nforged line", "")]
    [InlineData("Your Bank/1.0.0", "")]
    [InlineData("org.example", "")]
    [InlineData("org.example/", "")]
    [InlineData("org.example/v1", "")]
    public void OnlyAWellFormedPluginAndVersionIsShown(string? generator, string shown)
    {
        Assert.Equal(shown, DaemonCore.ShownGenerator(generator));
    }

    [Fact]
    public void ALongMadeUpLabelIsNotShown()
    {
        Assert.Equal(string.Empty, DaemonCore.ShownGenerator(new string('a', 200) + "/1.0.0"));
    }
}
