// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Controls;
using Avalonia.VisualTree;
using BitBook.App.ViewModels;
using BitBook.Contracts.Daemon.V1;

namespace BitBook.App.Tests;

/// <summary>
/// The Devices page on a device that doesn't keep the identity key (TODO 5.2): it asks for the recovery phrase instead of
/// the passphrase, and sends the phrase, never both.
/// </summary>
public sealed class DevicesTests
{
    [Fact]
    public async Task WithoutTheIdentityKeyThePageSendsTheRecoveryPhrase()
    {
        TestRig rig = WithoutKey();
        InlineUiThread ui = new();
        ShellViewModel shell = new(rig.Services, ui);
        DevicesViewModel page = new(rig.Services, ui, shell);
        await page.LoadAsync(CancellationToken.None);
        Assert.False(page.HoldsIdentityKey);

        page.Passphrase = "not used here";
        page.RecoveryPhrase = "  the twenty four words  ";
        await page.RevokeAsync(page.Devices[0]);

        RevokeDeviceRequest sent = Assert.Single(rig.Daemon.RequestsTo<RevokeDeviceRequest>("RevokeDevice"));
        Assert.Equal(string.Empty, sent.Passphrase);
        Assert.Equal("the twenty four words", sent.RecoveryPhrase);
        Assert.Empty(page.RecoveryPhrase);
    }

    [Fact]
    public async Task WithTheIdentityKeyThePageSendsThePassphrase()
    {
        TestRig rig = LayoutTests.Populated();
        rig.Daemon.On<RevokeDeviceRequest>("RevokeDevice", r => new DeviceInfo { Endpoint = r.Endpoint, Revoked = true });
        InlineUiThread ui = new();
        DevicesViewModel page = new(rig.Services, ui, new ShellViewModel(rig.Services, ui));
        await page.LoadAsync(CancellationToken.None);
        Assert.True(page.HoldsIdentityKey);

        page.Passphrase = "secret";
        await page.RevokeAsync(page.Devices[0]);
        RevokeDeviceRequest sent = Assert.Single(rig.Daemon.RequestsTo<RevokeDeviceRequest>("RevokeDevice"));
        Assert.Equal("secret", sent.Passphrase);
        Assert.Equal(string.Empty, sent.RecoveryPhrase);
    }

    [Fact]
    public async Task OneKindOfDeviceIsChosenAndTheNextOneStartsAsYourOwnComputer()
    {
        TestRig rig = LayoutTests.Populated();
        rig.Daemon.On<AddDeviceRequest>("AddDevice", r => new AddDeviceResponse { Device = new DeviceInfo { Name = "Box", Role = r.Role } });
        InlineUiThread ui = new();
        DevicesViewModel page = new(rig.Services, ui, new ShellViewModel(rig.Services, ui));
        await page.LoadAsync(CancellationToken.None);
        Assert.Equal((true, false, false), (page.AsOwn, page.AsNode, page.AsStorage));

        page.AsNode = true;
        Assert.Equal((false, true, false), (page.AsOwn, page.AsNode, page.AsStorage));
        page.AsStorage = true;
        Assert.Equal((false, false, true), (page.AsOwn, page.AsNode, page.AsStorage));
        await page.AddAsync();
        Assert.Equal((true, false, false), (page.AsOwn, page.AsNode, page.AsStorage));
        await page.AddAsync();

        Assert.Equal([DeviceRole.Storage, DeviceRole.Full], rig.Daemon.RequestsTo<AddDeviceRequest>("AddDevice").Select(r => r.Role));
    }

    [Theory]
    [MemberData(nameof(LayoutTests.Widths), MemberType = typeof(LayoutTests))]
    public Task ThePhraseFieldRendersAtEveryWidth(int width, SizeClass size)
    {
        _ = size;
        return HeadlessUi.RunAsync(async () =>
        {
            (ShellViewModel shell, Window window, TestRig rig) = LayoutTests.OpenRig(width, DaemonState.Running);
            Answer(rig);
            DevicesViewModel page = new(rig.Services, new InlineUiThread(), shell);
            shell.ShowDetail(page);
            await page.LoadAsync(CancellationToken.None);
            HeadlessUi.Settle();
            LayoutTests.CaptureFrame(window, $"Devices-NoIdentityKey-{width}");
            Assert.Contains(window.GetVisualDescendants().OfType<TextBox>(), t => t.IsEffectivelyVisible && t.PlaceholderText == Localization.Strings.YourRecoveryPhraseToAddRevokeOr);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBox>(), t => t.IsEffectivelyVisible && t.PlaceholderText == Localization.Strings.YourPassphraseToAddRevokeOr);
            window.Close();
        });
    }

    /// <summary>The populated daemon, as a running device of API 5 that doesn't keep the identity key.</summary>
    private static TestRig WithoutKey()
    {
        TestRig rig = LayoutTests.Populated();
        Answer(rig);
        return rig;
    }

    private static void Answer(TestRig rig)
    {
        rig.Daemon.On<GetStatusRequest>("GetStatus", _ => new Status { State = DaemonState.Running, Identity = "bb1me", ApiVersion = 5, HoldsIdentityKey = false });
        rig.Daemon.On<RevokeDeviceRequest>("RevokeDevice", r => new DeviceInfo { Endpoint = r.Endpoint, Revoked = true });
    }
}
