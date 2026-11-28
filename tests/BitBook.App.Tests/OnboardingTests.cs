// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.App.ViewModels;
using BitBook.Contracts.Daemon.V1;

namespace BitBook.App.Tests;

/// <summary>Onboarding's relay step (TODO 5.13): a relay can be added now or later.</summary>
public sealed class OnboardingTests
{
    [Fact]
    public void TheRelayStepCanBeSkippedAndNothingIsSaved()
    {
        TestRig rig = LayoutTests.Populated();
        InlineUiThread ui = new();
        OnboardingViewModel onboarding = new(rig.Services, ui, new ShellViewModel(rig.Services, ui)) { Step = OnboardingStep.Relay };

        onboarding.SkipRelayCommand.Execute(null);

        // On to the next step, with no relay setting written: the shell's "No relay" warning tells the user later.
        Assert.Equal(OnboardingStep.TrustNetwork, onboarding.Step);
        Assert.Empty(rig.Daemon.RequestsTo<SetSettingRequest>("SetSetting"));
        Assert.Empty(onboarding.Error);
    }
}
