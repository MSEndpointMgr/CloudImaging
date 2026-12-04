using System.Net;
using System.Net.Http;
using System.Text;
using CloudImaging.Client.Services;
using CloudImaging.Client.ViewModels;
using FluentAssertions;
using Xunit;

namespace CloudImaging.Client.Tests;

/// <summary>
/// Startup prerequisite checks (local disk, network, Device Gateway) and how Operation Selection
/// gates its operations on them. No real disks, adapters or network are touched.
/// </summary>
public sealed class StartupReadinessTests
{
    private static readonly LocalDisk Disk = new(0, "Samsung SSD 980", 512_110_190_592);

    private static StartupViewModel Checks(
        GatewayProbeResult probe,
        IReadOnlyList<LocalDisk>? disks = null,
        string? adapter = "Intel Ethernet (10.0.0.5)",
        bool autopilotToolingPresent = false) =>
        new(_ => Task.FromResult(probe), autopilotToolingPresent,
            findLocalDisks: () => disks ?? [Disk],
            findNetworkAdapter: () => adapter,
            networkWait: TimeSpan.FromMilliseconds(50));

    [Fact]
    public async Task Run_PassesEveryCheck_WhenTheDeviceIsReady()
    {
        var vm = Checks(new GatewayProbeResult(GatewayReachability.Reachable, null));

        var readiness = await vm.RunAsync();

        readiness.CanReachService.Should().BeTrue();
        readiness.LocalDiskCount.Should().Be(1);
        vm.Checks.Should().OnlyContain(c => c.State == StartupCheckState.Passed);
        vm.DiskCheck.Detail.Should().Be("Samsung SSD 980 (512 GB)");
        vm.NetworkCheck.Detail.Should().Be("Intel Ethernet (10.0.0.5)");
    }

    [Fact]
    public async Task Run_ReportsNoNetwork_WhenNoAdapterComesUpAndTheGatewayIsUnreachable()
    {
        var vm = Checks(new GatewayProbeResult(GatewayReachability.Unreachable, null), adapter: null);

        var readiness = await vm.RunAsync();

        readiness.Gateway.Should().Be(GatewayReachability.NoNetwork);
        vm.NetworkCheck.State.Should().Be(StartupCheckState.Failed);
        vm.ServiceCheck.State.Should().Be(StartupCheckState.Failed);
    }

    [Fact]
    public async Task Run_TrustsTheGateway_WhenItAnswersWithoutAnIpv4Adapter()
    {
        var vm = Checks(new GatewayProbeResult(GatewayReachability.Reachable, null), adapter: null);

        var readiness = await vm.RunAsync();

        readiness.CanReachService.Should().BeTrue("an IPv6-only network can still reach the gateway");
        vm.NetworkCheck.State.Should().Be(StartupCheckState.Passed);
    }

    [Fact]
    public async Task Run_KeepsGatewayFailuresDistinct_WhenTheDeviceIsOnline()
    {
        var vm = Checks(new GatewayProbeResult(GatewayReachability.ServiceUnavailable, null));

        var readiness = await vm.RunAsync();

        readiness.Gateway.Should().Be(GatewayReachability.ServiceUnavailable);
        vm.NetworkCheck.State.Should().Be(StartupCheckState.Passed);
        vm.ServiceCheck.State.Should().Be(StartupCheckState.Failed);
    }

    [Theory]
    [InlineData(0, StartupCheckState.Failed)]
    [InlineData(2, StartupCheckState.Warning)]
    public async Task Run_FlagsADiskCountImagingCannotUse(int diskCount, StartupCheckState expected)
    {
        var disks = Enumerable.Range(0, diskCount).Select(i => Disk with { Index = i }).ToList();
        var vm = Checks(new GatewayProbeResult(GatewayReachability.Reachable, null), disks);

        var readiness = await vm.RunAsync();

        readiness.LocalDiskCount.Should().Be(diskCount);
        vm.DiskCheck.State.Should().Be(expected);
    }

    [Fact]
    public async Task Run_DoesNotBlock_WhenTheDisksCannotBeRead()
    {
        var vm = new StartupViewModel(_ => Task.FromResult(new GatewayProbeResult(GatewayReachability.Reachable, null)), false,
            findLocalDisks: () => throw new InvalidOperationException("WMI unavailable"),
            findNetworkAdapter: () => "Ethernet (10.0.0.5)");

        var readiness = await vm.RunAsync();

        readiness.LocalDiskCount.Should().BeNull();
        vm.DiskCheck.State.Should().Be(StartupCheckState.Warning);
    }

    [Theory]
    [InlineData(true, AutopilotAvailabilityState.Enabled)]
    [InlineData(false, AutopilotAvailabilityState.Disabled)]
    [InlineData(null, AutopilotAvailabilityState.Unreachable)]
    public async Task Run_ResolvesAutopilotFromTheSameProbe(bool? enabled, AutopilotAvailabilityState expected)
    {
        var vm = Checks(new GatewayProbeResult(GatewayReachability.Reachable, enabled), autopilotToolingPresent: true);

        (await vm.RunAsync()).AutopilotAvailability.Should().Be(expected);
    }

    // Device Gateway probe

    [Theory]
    [InlineData(HttpStatusCode.OK, GatewayReachability.Reachable)]
    [InlineData(HttpStatusCode.NotFound, GatewayReachability.Reachable)]
    [InlineData(HttpStatusCode.Unauthorized, GatewayReachability.CertificateRejected)]
    [InlineData(HttpStatusCode.Forbidden, GatewayReachability.CertificateRejected)]
    [InlineData(HttpStatusCode.ServiceUnavailable, GatewayReachability.ServiceUnavailable)]
    public async Task Probe_ClassifiesTheGatewayAnswer(HttpStatusCode status, GatewayReachability expected)
    {
        var gateway = Gateway(_ => new HttpResponseMessage(status) { Content = new StringContent("""{"enabled":true}""", Encoding.UTF8, "application/json") });

        var result = await gateway.ProbeAsync();

        result.Reachability.Should().Be(expected);
        result.AutopilotEnabled.Should().Be(status == HttpStatusCode.OK ? true : null);
    }

    [Fact]
    public async Task Probe_ReportsUnreachable_WhenTheHostCannotBeResolved()
    {
        var gateway = Gateway(_ => throw new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known."));

        (await gateway.ProbeAsync()).Reachability.Should().Be(GatewayReachability.Unreachable);
    }

    [Fact]
    public async Task Probe_ReportsNotConfigured_WithoutAServiceAddress()
    {
        var gateway = new DeviceGatewayApiClient(new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Should not be called."))));

        (await gateway.ProbeAsync()).Reachability.Should().Be(GatewayReachability.NotConfigured);
    }

    // Operation Selection gating

    [Fact]
    public async Task OperationSelection_DisablesEverything_WhenTheServiceCannotBeReached()
    {
        var rechecked = false;
        var readiness = new StartupReadiness(1, GatewayReachability.NoNetwork, AutopilotAvailabilityState.Unreachable);
        var vm = Selection(readiness, _ => { rechecked = true; return Task.FromResult(readiness with { Rechecked = true }); });

        vm.IsServiceBlocked.Should().BeTrue();
        vm.IsImagingSelectable.Should().BeFalse();
        vm.IsAutopilotSelectable.Should().BeFalse();
        vm.SelectedOperation.Should().BeNull();
        vm.CanContinue.Should().BeFalse();
        vm.ConnectivityTitle.Should().Be("No network connection");

        vm.SelectOperationCommand.Execute("Imaging");
        vm.SelectedOperation.Should().BeNull();

        await vm.RecheckAsync();
        rechecked.Should().BeTrue();
    }

    [Fact]
    public void OperationSelection_KeepsAutopilot_WhenOnlyTheDiskIsMissing()
    {
        var vm = Selection(new StartupReadiness(0, GatewayReachability.Reachable, AutopilotAvailabilityState.Enabled));

        vm.IsServiceBlocked.Should().BeFalse();
        vm.IsImagingSelectable.Should().BeFalse();
        vm.ImagingCardDescription.Should().StartWith("No local disk detected");
        vm.IsAutopilotSelectable.Should().BeTrue("registering a hash never touches the disk");
        vm.SelectedOperation.Should().BeNull();

        vm.SelectOperationCommand.Execute("Autopilot");
        vm.CanContinue.Should().BeTrue();
    }

    [Fact]
    public void OperationSelection_PreselectsImaging_WhenEverythingIsReady()
    {
        var vm = Selection(new StartupReadiness(1, GatewayReachability.Reachable, AutopilotAvailabilityState.Enabled));

        vm.SelectedOperation.Should().Be("Imaging");
        vm.CanContinue.Should().BeTrue();
        vm.IsServiceBlocked.Should().BeFalse();
    }

    // Boot media update

    private static StartupViewModel ChecksWithUpdate(
        GatewayReachability gateway,
        Func<CancellationToken, Task<BootImageUpdateCheck>> checkUpdate,
        string? adapter = "Intel Ethernet (10.0.0.5)",
        Func<Action<BootImageUpdateProgress>, CancellationToken, Task<BootImageApplyResult>>? applyUpdate = null,
        Action? restart = null,
        Func<bool>? holdRestart = null) =>
        new(_ => Task.FromResult(new GatewayProbeResult(gateway, null)), false,
            findLocalDisks: () => [Disk],
            findNetworkAdapter: () => adapter,
            networkWait: TimeSpan.FromMilliseconds(50),
            checkBootImageUpdate: checkUpdate,
            applyBootImageUpdate: applyUpdate,
            restartDevice: restart,
            holdRestart: holdRestart);

    private static Task<BootImageUpdateCheck> Offering(CancellationToken _) =>
        Task.FromResult(new BootImageUpdateCheck(BootImageUpdateStatus.UpdateAvailable, "2026.10.2", "2026.10.1"));

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the screen should reach that state within seconds");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Update_IsSkipped_WithoutAskingTheService_WhenThereIsNoNetwork()
    {
        var asked = false;
        var vm = ChecksWithUpdate(GatewayReachability.Unreachable, _ => { asked = true; return Task.FromResult(new BootImageUpdateCheck(BootImageUpdateStatus.UpToDate)); }, adapter: null);

        await vm.RunAsync();

        asked.Should().BeFalse("the update check only runs once the network and service are known to work");
        vm.UpdateCheck.State.Should().Be(StartupCheckState.Skipped);
        vm.UpdateCheck.Detail.Should().Be("Skipped: no network.");
        vm.Checks.Should().HaveCount(4);
    }

    [Theory]
    [InlineData(BootImageUpdateStatus.UpToDate, StartupCheckState.Passed, "Up to date (2026.10.1).")]
    [InlineData(BootImageUpdateStatus.Failed, StartupCheckState.Skipped, "Could not check. The current boot image is kept.")]
    public async Task Update_ReportsTheOutcome_WithoutEverFailingStartup(BootImageUpdateStatus status, StartupCheckState expected, string detail)
    {
        var vm = ChecksWithUpdate(GatewayReachability.Reachable, _ => Task.FromResult(new BootImageUpdateCheck(status, "2026.10.1")));

        var readiness = await vm.RunAsync();

        readiness.CanReachService.Should().BeTrue();
        readiness.RestartRequired.Should().BeFalse();
        vm.UpdateCheck.State.Should().Be(expected);
        vm.UpdateCheck.Detail.Should().Be(detail);
    }

    [Fact]
    public async Task Update_IsFollowedOnScreen_ThenCountsDownToARestart()
    {
        var seen = new List<(string Heading, string Lead, string Detail, int? Percent, bool Caution)>();
        var restarts = 0;
        var covered = false;
        StartupViewModel? vm = null;
        vm = ChecksWithUpdate(GatewayReachability.Reachable, Offering,
            applyUpdate: (report, ct) =>
            {
                ct.CanBeCanceled.Should().BeFalse("the startup time limit must not cut a boot image download short");
                foreach (var p in new[]
                {
                    new BootImageUpdateProgress(BootImageUpdatePhase.Downloading, 50, 320_000_000, 640_000_000),
                    new BootImageUpdateProgress(BootImageUpdatePhase.Verifying, 40),
                    new BootImageUpdateProgress(BootImageUpdatePhase.Applying, 30, 192_000_000, 640_000_000),
                })
                {
                    report(p);
                    vm!.RestartRequired.Should().BeFalse();
                    seen.Add((vm.Heading, vm.Lead, vm.UpdateCheck.Detail, vm.UpdateCheck.Percent, vm.IsUpdating));
                }
                return Task.FromResult(BootImageApplyResult.Applied);
            },
            restart: () => restarts++,
            holdRestart: () => covered);

        var readiness = await vm.RunAsync();

        const string heading = "Updating the boot image";
        const string lead = "From 2026.10.1 to 2026.10.2 on this USB drive";
        seen.Should().Equal(
            (heading, lead, "Downloading: 320 of 640 MB", 50, true),
            (heading, lead, "Verifying the download…", 40, true),
            (heading, lead, "Writing to the USB drive…", 30, true));
        readiness.RestartRequired.Should().BeTrue();
        vm.Heading.Should().Be("Boot image updated");
        vm.Lead.Should().Be("This USB drive now has 2026.10.2");
        vm.IsUpdating.Should().BeFalse("the caution ends with the update");
        vm.HasUpdateProblem.Should().BeFalse();
        vm.UpdateCheck.State.Should().Be(StartupCheckState.Passed);
        vm.UpdateCheck.Detail.Should().Be("Updated to 2026.10.2.");
        vm.UpdateCheck.HasBadge.Should().BeFalse("the countdown says what happens next");
        vm.UpdateCheck.HasPercent.Should().BeFalse();
        vm.RestartCountdownPercent.Should().Be(100);

        // The countdown of Imaging Complete: it starts over while the log viewer covers it.
        covered = true;
        for (var i = 0; i < 30; i++)
        {
            vm.TickRestartCountdown();
        }
        restarts.Should().Be(0, "the technician cannot see the countdown behind the log viewer");
        vm.RestartCountdownSecondsRemaining.Should().Be(10);

        covered = false;
        for (var i = 0; i < 9; i++)
        {
            vm.TickRestartCountdown();
        }
        restarts.Should().Be(0);
        vm.TickRestartCountdown();
        vm.TickRestartCountdown();
        restarts.Should().Be(1, "the device restarts once, when the countdown reaches zero");
    }

    [Fact]
    public async Task Update_ThatFails_WaitsForContinue_AndKeepsTheCurrentImage()
    {
        var vm = ChecksWithUpdate(GatewayReachability.Reachable, Offering,
            applyUpdate: (_, _) => Task.FromResult(BootImageApplyResult.Kept));

        var run = vm.RunAsync();
        await WaitUntil(() => vm.HasUpdateProblem);

        run.IsCompleted.Should().BeFalse("the problem must not flash by before Operation Selection opens");
        vm.Heading.Should().Be("The boot image was not updated");
        vm.Lead.Should().Be("This USB drive keeps 2026.10.1 and still starts");
        vm.UpdateCheck.State.Should().Be(StartupCheckState.Warning);
        vm.UpdateCheck.Detail.Should().Be("Could not update to 2026.10.2.");
        vm.IsUpdating.Should().BeFalse();

        vm.ContinueCommand.Execute(null);
        var readiness = await run;

        readiness.RestartRequired.Should().BeFalse();
        readiness.CanReachService.Should().BeTrue();
    }

    [Theory]
    [InlineData(BootImageApplyResult.NoRoom, "This USB drive keeps 2026.10.1 and still starts. Prepare it again in Media Builder to make room for updates.", "No room for 2026.10.2 on the USB drive.", false)]
    [InlineData(BootImageApplyResult.WriteProtected, "This USB drive keeps 2026.10.1 and still starts. Turn off its write protection and try again, or continue.", "The USB drive is write-protected.", true)]
    [InlineData(BootImageApplyResult.Kept, "This USB drive keeps 2026.10.1 and still starts", "Could not update to 2026.10.2.", true)]
    public async Task Update_ThatFails_SaysWhatCanBeDone(BootImageApplyResult result, string lead, string detail, bool canTryAgain)
    {
        var vm = ChecksWithUpdate(GatewayReachability.Reachable, Offering, applyUpdate: (_, _) => Task.FromResult(result));

        var run = vm.RunAsync();
        await WaitUntil(() => vm.HasUpdateProblem);

        vm.Heading.Should().Be("The boot image was not updated");
        vm.Lead.Should().Be(lead);
        vm.UpdateCheck.State.Should().Be(StartupCheckState.Warning);
        vm.UpdateCheck.Detail.Should().Be(detail);
        vm.CanTryAgain.Should().Be(canTryAgain, "Try again is only offered when a second try can work");

        vm.ContinueCommand.Execute(null);
        (await run).RestartRequired.Should().BeFalse();
    }

    [Fact]
    public async Task Update_ThatLeavesTheDriveWithoutABootImage_SaysSo_AndTryAgainWritesIt()
    {
        var leads = new List<string>();
        StartupViewModel? vm = null;
        vm = ChecksWithUpdate(GatewayReachability.Reachable, Offering,
            applyUpdate: (_, _) =>
            {
                leads.Add(vm!.Lead);
                return Task.FromResult(leads.Count == 1 ? BootImageApplyResult.MediaWithoutBootImage : BootImageApplyResult.Applied);
            });

        var run = vm.RunAsync();
        await WaitUntil(() => vm.HasUpdateProblem);

        run.IsCompleted.Should().BeFalse();
        vm.Heading.Should().Be("This USB drive no longer starts");
        vm.Lead.Should().Be("Try again, or prepare it again in Media Builder before you restart. This device can still be imaged now.");
        vm.UpdateCheck.State.Should().Be(StartupCheckState.Failed);
        vm.UpdateCheck.Detail.Should().Be("Could not write 2026.10.2 to the USB drive.");

        vm.TryAgainCommand.Execute(null);
        var readiness = await run;

        leads.Should().Equal("From 2026.10.1 to 2026.10.2 on this USB drive", "Writing 2026.10.2 to this USB drive");
        readiness.RestartRequired.Should().BeTrue();
        vm.Heading.Should().Be("Boot image updated");
        vm.HasUpdateProblem.Should().BeFalse();
    }

    [Fact]
    public async Task Update_ThatThrows_IsSkipped()
    {
        var vm = ChecksWithUpdate(GatewayReachability.Reachable, _ => throw new HttpRequestException("No such host is known."));

        await vm.RunAsync();

        vm.UpdateCheck.State.Should().Be(StartupCheckState.Skipped);
    }

    private static OperationSelectionViewModel Selection(StartupReadiness readiness, Func<CancellationToken, Task<StartupReadiness>>? recheck = null) =>
        new(Gateway(_ => new HttpResponseMessage(HttpStatusCode.OK)), (_, _) => { },
            autopilotToolingPresent: true, navigateToAutopilot: () => { },
            autopilotAvailability: readiness.AutopilotAvailability, readiness: readiness, recheck: recheck,
            readNetwork: () => NetworkSnapshot.Empty);

    private static DeviceGatewayApiClient Gateway(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(new HttpClient(new StubHandler(respond)) { BaseAddress = new Uri("https://gw.example.com") });

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
