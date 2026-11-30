using System.IO;
using CloudImaging.Client.Services;
using CloudImaging.Client.ViewModels;
using CloudImaging.Contracts.Enums;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CloudImaging.Client.Tests;

/// <summary>
/// Tests for the imaging workflow view model: background download/apply with no UI blocking (T047, FR-006, FR-007).
/// </summary>
public sealed class ImagingWorkflowViewModelTests
{
    // ── Prepare setup run decision ───────────────────────────────────────────

    private static readonly CloudImaging.Client.Services.Setup.SpecializeInstaller HandedOver = new(
        "HP Hotkey Support",
        [new CloudImaging.Client.Services.Setup.SpecializeInstallerFile(@"CloudImaging\Drivers\sp1\setup.exe", "ab")],
        new CloudImaging.Client.Services.Setup.SpecializeInstallerCommand(@"CloudImaging\Drivers\sp1\setup.exe", "/s", @"CloudImaging\Drivers\sp1"),
        600,
        [0, 3010],
        []);

    [Fact]
    public void PrepareSetup_RunsWithoutAProfile_WhenSpecializeWorkIsHandedOver()
    {
        ImagingWorkflowViewModel.ShouldRunPrepareSetup(CloudImaging.Client.Services.Setup.SetupProfileLoadStatus.None, [HandedOver]).Should().BeTrue();
        ImagingWorkflowViewModel.ShouldRunPrepareSetup(CloudImaging.Client.Services.Setup.SetupProfileLoadStatus.None, []).Should().BeFalse();
        ImagingWorkflowViewModel.ShouldRunPrepareSetup(CloudImaging.Client.Services.Setup.SetupProfileLoadStatus.Loaded, []).Should().BeTrue();
    }

    [Fact]
    public void PrepareSetupInput_PassesTheHandedOverInstallersThroughUnchanged()
    {
        IReadOnlyList<CloudImaging.Client.Services.Setup.SpecializeInstaller> installers = [HandedOver];
        var none = new CloudImaging.Client.Services.Setup.SetupProfileLoadResult(CloudImaging.Client.Services.Setup.SetupProfileLoadStatus.None, null, null, null);
        var sessionId = Guid.NewGuid();

        var input = ImagingWorkflowViewModel.BuildPrepareSetupInput(none, installers, @"W:\", CloudImaging.Contracts.Models.MachineArchitecture.X64, sessionId);

        input.SpecializeInstallers.Should().BeSameAs(installers);
        input.ProfileName.Should().BeNull();
        input.ProfileVersion.Should().BeNull();
        input.SessionId.Should().Be(sessionId);
    }

    [Fact]
    public void BootImage_SupportsPowerShell_OnlyWhenPowerShellIsInSystem32()
    {
        BootImageCapabilities.SupportsPowerShell(p => p == @"X:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", @"X:\Windows\System32").Should().BeTrue();
        BootImageCapabilities.SupportsPowerShell(_ => false, @"X:\Windows\System32").Should().BeFalse();
        BootImageCapabilities.SupportsPowerShell(_ => throw new IOException(), @"X:\Windows\System32").Should().BeFalse();
    }

    // ── ProgressViewModel state machine ──────────────────────────────────────

    [Fact]
    public void ProgressViewModel_ConfigureSteps_PutsInstallDriversRightAfterApplyImage_AndHidesItOtherwise()
    {
        var vm = new ProgressViewModel();

        vm.ConfigureSteps(includePrepareSetup: true, includeInstallDrivers: true);
        vm.Steps.Select(s => s.Step).Should().ContainInOrder(ImagingStepName.ApplyImage, ImagingStepName.InstallDrivers, ImagingStepName.PrepareSetup, ImagingStepName.ConfigureBoot);
        vm.Steps.Single(s => s.Step == ImagingStepName.InstallDrivers).Label.Should().Be("Install Drivers");

        vm.ConfigureSteps(includePrepareSetup: false);
        vm.Steps.Should().NotContain(s => s.Step == ImagingStepName.InstallDrivers || s.Step == ImagingStepName.PrepareSetup);
    }

    [Fact]
    public void ShouldRunPrepareSetup_IsTrue_WhenInstallDriversHandedOverInstallers()
    {
        var installer = new CloudImaging.Client.Services.Setup.SpecializeInstaller("HP Audio", [], new("x\\HPUP.exe", "/s", "x"), 1200, [0, 3010], ["CloudImaging\\Drivers\\000-sp1"]);

        ImagingWorkflowViewModel.ShouldRunPrepareSetup(CloudImaging.Client.Services.Setup.SetupProfileLoadStatus.None, [installer]).Should().BeTrue();
    }

    [Fact]
    public void ProgressViewModel_DefaultsToZeroPercent()
    {
        var vm = new ProgressViewModel();
        vm.OverallPercent.Should().Be(0, "initial progress must be 0%");
    }

    [Fact]
    public void ProgressViewModel_UpdateStep_ChangesState()
    {
        var vm = new ProgressViewModel();
        var formatStep = vm.Steps.Single(s => s.Step == ImagingStepName.FormatDisk);

        vm.UpdateStep(ImagingStepName.FormatDisk, ImagingStepStatus.InProgress);
        formatStep.State.Should().Be(ProgressStepState.Active, "active step must report the Active state");

        vm.UpdateStep(ImagingStepName.FormatDisk, ImagingStepStatus.Completed);
        formatStep.State.Should().Be(ProgressStepState.Done, "Completed step must report the Done state");
        formatStep.Caption.Should().Contain("Completed", "a completed step shows a duration caption");
    }

    [Fact]
    public void ProgressViewModel_AllThreeSteps_CanBeTrackedIndependently()
    {
        var vm = new ProgressViewModel();

        vm.UpdateStep(ImagingStepName.FormatDisk, ImagingStepStatus.Completed);
        vm.UpdateStep(ImagingStepName.DownloadImage, ImagingStepStatus.InProgress);
        vm.UpdateStep(ImagingStepName.ApplyImage, ImagingStepStatus.Pending);

        vm.Steps.Single(s => s.Step == ImagingStepName.FormatDisk).State.Should().Be(ProgressStepState.Done, "FormatDisk is Completed");
        vm.Steps.Single(s => s.Step == ImagingStepName.DownloadImage).State.Should().Be(ProgressStepState.Active, "DownloadImage is InProgress");
        vm.Steps.Single(s => s.Step == ImagingStepName.ApplyImage).State.Should().Be(ProgressStepState.Pending, "ApplyImage is Pending");
    }

    // ── AC power wait before Format disk ──────────────────────────────────────

    [Theory]
    [InlineData(PowerSource.Ac)]
    [InlineData(PowerSource.Unknown)]
    public async Task AcPowerWait_DoesNotHoldADevice_ThatIsNotOnBattery(PowerSource power)
    {
        var notified = 0;
        var delays = new List<TimeSpan>();

        var waited = await ImagingWorkflowViewModel.WaitWhileOnBatteryAsync(() => power, () => { notified++; return Task.CompletedTask; }, (delay, _) => { delays.Add(delay); return Task.CompletedTask; }, CancellationToken.None);

        waited.Should().BeFalse();
        notified.Should().Be(0);
        delays.Should().BeEmpty();
    }

    [Fact]
    public async Task AcPowerWait_HoldsUntilTheAdapterIsConnected_AndAnnouncesTheWaitOnce()
    {
        var readings = new Queue<PowerSource>([PowerSource.Battery, PowerSource.Battery, PowerSource.Battery, PowerSource.Ac]);
        var notified = 0;
        var delays = new List<TimeSpan>();

        var waited = await ImagingWorkflowViewModel.WaitWhileOnBatteryAsync(readings.Dequeue, () => { notified++; return Task.CompletedTask; }, (delay, _) => { delays.Add(delay); return Task.CompletedTask; }, CancellationToken.None);

        waited.Should().BeTrue();
        notified.Should().Be(1);
        delays.Should().Equal(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        readings.Should().BeEmpty();
    }

    [Fact]
    public async Task AcPowerWait_EndsWhenThePowerSourceCanNoLongerBeRead()
    {
        var readings = new Queue<PowerSource>([PowerSource.Battery, PowerSource.Unknown]);

        var waited = await ImagingWorkflowViewModel.WaitWhileOnBatteryAsync(readings.Dequeue, () => Task.CompletedTask, (_, _) => Task.CompletedTask, CancellationToken.None);

        waited.Should().BeTrue();
        readings.Should().BeEmpty();
    }

    // ── Background processing must not block UI thread ────────────────────────

    [Fact]
    public void ImageDownloadService_ExposesAsync_DownloadMethod()
    {
        // The download method must be async to avoid blocking the WinPE UI thread (FR-007)
        var method = typeof(ImageDownloadService).GetMethod("EnsureLocalWimAsync");
        method.Should().NotBeNull("EnsureLocalWimAsync must exist");
        method!.ReturnType.Should().BeAssignableTo<System.Threading.Tasks.Task>(
            "download must return Task (async) to prevent UI blocking");
    }

    [Fact]
    public void ImageApplyService_ExposesAsync_ApplyMethod()
    {
        var method = typeof(ImageApplyService).GetMethod("ApplyAsync");
        method.Should().NotBeNull();
        method!.ReturnType.Should().BeAssignableTo<System.Threading.Tasks.Task>(
            "DISM apply must be async to prevent UI thread blocking");
    }

    // ── SAS refresh coordinator ───────────────────────────────────────────────

    [Fact]
    public void SasRefreshCoordinator_DefaultThreshold_Is15Minutes()
    {
        // SAS is refreshed when < 15 minutes remain (FR-025)
        var threshold = SasRefreshCoordinator.RefreshThreshold;
        threshold.TotalMinutes.Should().Be(15, "SAS token refresh threshold is 15 minutes");
    }

    // ── Overall progress increases as steps complete ─────────────────────────

    [Fact]
    public void ProgressViewModel_OverallPercent_CanBeSet()
    {
        var vm = new ProgressViewModel();
        vm.OverallPercent = 50;
        vm.OverallPercent.Should().Be(50, "OverallPercent must be settable");
    }

    [Fact]
    public void ProgressViewModel_StatusMessage_CanBeSet()
    {
        var vm = new ProgressViewModel();
        vm.StatusMessage = "Applying image…";
        vm.StatusMessage.Should().Be("Applying image…");
    }

    [Fact]
    public void ProgressViewModel_StatusMessage_SetOnEveryProgressTick_AddsOneActivityLine()
    {
        var vm = new ProgressViewModel();
        var statusChanges = 0;
        vm.PropertyChanged += (_, e) => statusChanges += e.PropertyName == nameof(ProgressViewModel.StatusMessage) ? 1 : 0;

        // DISM reports progress several times a second and every tick sets the same status.
        for (var tick = 0; tick < 100; tick++)
        {
            vm.StatusMessage = "Applying operating system image…";
        }

        vm.StatusMessage = "Applying recovery image…";

        vm.LogText.Split('\n').Should().SatisfyRespectively(
            line => line.Should().EndWith("  Applying operating system image…"),
            line => line.Should().EndWith("  Applying recovery image…"));
        statusChanges.Should().Be(2);
    }

    // ── On-screen error detail truncation (FR-002b: no scrolling in ResultsView) ─────────────

    [Fact]
    public void BuildOnScreenErrorDetail_ShortDetail_IsReturnedUnchanged()
    {
        var detail = "diskpart exited with code -2147024894.";
        var result = InvokeBuildOnScreenErrorDetail(detail);
        result.Should().Be(detail);
    }

    [Fact]
    public void BuildOnScreenErrorDetail_LongDetail_TruncatesAtWordBoundary_NotMidWord()
    {
        // Regression test: a raw character-count cut previously produced "...DiskPar..." (cutting
        // the word "DiskPart" in half), which read as broken/unbounded rather than intentionally
        // summarized.
        var detail = string.Concat(Enumerable.Repeat("DiskPart succeeded in cleaning the disk. ", 20));

        var result = InvokeBuildOnScreenErrorDetail(detail);

        result.Should().Contain("See \"View Log\" for the full detail.");
        var summary = result[..result.IndexOf('…')];
        detail.Should().StartWith(summary, "the summary must be a verbatim, unmutated prefix of the original text");
        char.IsWhiteSpace(detail[summary.Length]).Should().BeTrue(
            "truncation must land right before a whitespace boundary, never mid-word");
    }

    private static string InvokeBuildOnScreenErrorDetail(string errorDetail)
    {
        var method = typeof(ImagingWorkflowViewModel).GetMethod(
            "BuildOnScreenErrorDetail",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        return (string)method.Invoke(null, [errorDetail])!;
    }

    // ── Setup profile fetch happens before the disk is touched ───────────────────────────────

    private sealed record PipelineRun(List<(string Path, string? Body)> Calls, ResultsViewModel.Outcome Outcome, string? Detail, ProgressViewModel Progress);

    /// <summary>
    /// Runs the pipeline against a fake Device Gateway until it navigates to Results. The session
    /// already has an image assigned, so the first thing after the assignment wait is the setup
    /// profile fetch; nothing here may reach Format disk.
    /// </summary>
    private static async Task<PipelineRun> RunUntilResultsAsync(Func<string, int, System.Net.Http.HttpResponseMessage> respond)
    {
        var counts = new Dictionary<string, int>();
        var calls = new List<(string, string?)>();
        var handler = new TestDoubles.RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            counts[path] = counts.GetValueOrDefault(path) + 1;
            return respond(path, counts[path]);
        });
        var gateway = new DeviceGatewayApiClient(new System.Net.Http.HttpClient(handler) { BaseAddress = new Uri("https://gw.example.com") });
        var sessionId = Guid.NewGuid();
        var status = new SessionStatusResponse
        {
            SessionId = sessionId,
            State = "SessionStarted",
            SasTokenUrl = "https://storage.example.com/os.wim?sig=x",
            Sha256Hash = "abc",
            OsImageArchitecture = CloudImaging.Contracts.Models.MachineArchitecturePlatform.HostArchitecture(),
        };
        var progress = new ProgressViewModel();
        var done = new TaskCompletionSource<(ResultsViewModel.Outcome, string?)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var vm = new ImagingWorkflowViewModel(gateway, sessionId, "SN1", status, progress,
            (outcome, _, detail, _) => done.TrySetResult((outcome, detail)), NullLoggerFactory.Instance, cacheRoot: System.IO.Path.GetTempPath());

        vm.Start();
        var (result, message) = await done.Task.WaitAsync(TimeSpan.FromSeconds(30));
        foreach (var (request, body) in handler.Requests)
        {
            calls.Add((request.RequestUri!.AbsolutePath, body));
        }
        return new PipelineRun(calls, result, message, progress);
    }

    private static System.Net.Http.HttpResponseMessage Ok() => new(System.Net.HttpStatusCode.OK);

    [Fact]
    public async Task SetupProfileFetchFailure_ReportsAFailedPrepareSetup_AndNeverFormatsTheDisk()
    {
        var run = await RunUntilResultsAsync((path, _) =>
        {
            if (path.EndsWith("/setup-profile", StringComparison.Ordinal))
            {
                var limited = new System.Net.Http.HttpResponseMessage((System.Net.HttpStatusCode)429);
                limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
                return limited;
            }
            return Ok();
        });

        run.Outcome.Should().Be(ResultsViewModel.Outcome.Failure);
        run.Detail.Should().Be(Services.Setup.SetupProfileContentLoader.DownloadFailedMessage);
        run.Calls.Count(c => c.Path.EndsWith("/setup-profile", StringComparison.Ordinal)).Should().Be(3);
        var reports = run.Calls.Where(c => c.Path.EndsWith("/progress", StringComparison.Ordinal)).Select(c => System.Text.Json.JsonDocument.Parse(c.Body!).RootElement).ToList();
        reports.Should().ContainSingle();
        reports[0].GetProperty("stepName").GetString().Should().Be("PrepareSetup");
        reports[0].GetProperty("status").GetString().Should().Be("Failed");
        reports[0].GetProperty("errorDetail").GetString().Should().Be(Services.Setup.SetupProfileContentLoader.DownloadFailedMessage);
        reports[0].TryGetProperty("items", out _).Should().BeFalse("a fetch failure has no items");
        run.Progress.Steps.Single(s => s.Step == ImagingStepName.FormatDisk).State.Should().Be(ProgressStepState.Pending);
        run.Progress.Steps.Single(s => s.Step == ImagingStepName.PrepareSetup).State.Should().Be(ProgressStepState.Failed);
    }

    [Fact]
    public async Task SessionEndingDuringFetch_FollowsTheTerminalState()
    {
        var run = await RunUntilResultsAsync((path, _) => path switch
        {
            _ when path.EndsWith("/setup-profile", StringComparison.Ordinal) => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.Conflict),
            _ when path.EndsWith("/status", StringComparison.Ordinal) => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new System.Net.Http.StringContent("""{"state":"SessionFailed"}""", System.Text.Encoding.UTF8, "application/json"),
            },
            _ => Ok(),
        });

        run.Outcome.Should().Be(ResultsViewModel.Outcome.Failure);
        run.Detail.Should().Be("The session failed before an image could be applied.");
        run.Calls.Should().NotContain(c => c.Path.EndsWith("/progress", StringComparison.Ordinal));
    }
}

