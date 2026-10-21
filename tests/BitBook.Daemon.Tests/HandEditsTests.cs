// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using BitBook.Daemon.Watching;

namespace BitBook.Daemon.Tests;

/// <summary>Reading what a hand edit of a signed record meant (SPEC §2.5 rule 5).</summary>
public sealed class HandEditsTests
{
    [Theory]
    [InlineData("---\nkind: post\nsig: ed25519:x\n---\nNew text\n", "New text\n")]
    [InlineData("---\r\nkind: post\r\n---\r\nWindows\r\nlines\r\n", "Windows\nlines\n")]
    [InlineData("Just text, front matter gone\n", "Just text, front matter gone\n")]
    [InlineData("---\nkind: post\n---", "")]
    [InlineData("---\nkind: post\n---\n", "")]
    public void TheBodyFollowsTheFrontMatter(string file, string body)
    {
        Assert.Equal(body, HandEdits.Body(Encoding.UTF8.GetBytes(file)));
    }

    [Fact]
    public void AnUnclosedFrontMatterHasNoClearBody()
    {
        Assert.Null(HandEdits.Body("---\nkind: post\nsome text\n"u8));
    }

    [Theory]
    [InlineData("---\nkind: profile\nname: Alicia\n---\nbio\n", "Alicia")]
    [InlineData("---\nname: \"Al \\\"Ali\\\" ce\"\n---\n", "Al \"Ali\" ce")]
    [InlineData("---\nname:   spaced  \n---\n", "spaced")]
    [InlineData("---\nkind: profile\n---\nname: in the body\n", null)]
    [InlineData("name: no front matter\n", null)]
    [InlineData("---\nname: \"unterminated\n---\n", null)]
    public void TheNameComesFromTheFrontMatterOnly(string file, string? name)
    {
        Assert.Equal(name, HandEdits.Name(Encoding.UTF8.GetBytes(file)));
    }
}
