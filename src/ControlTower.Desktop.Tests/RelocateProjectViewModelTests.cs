using System.IO;
using ControlTower.Core.Contracts;
using ControlTower.Core.Models;
using ControlTower.Desktop.ViewModels;

namespace ControlTower.Desktop.Tests;

public sealed class RelocateProjectViewModelTests
{
    [Fact]
    public Task Preflight_ChangingDestinationDiscardsLateSuccessAndAllowsRetry() =>
        StaDispatcher.RunAsync(async () =>
        {
            var pending = new TaskCompletionSource<RelocatePreflightResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var service = new Relocation { Preflight = _ => pending.Task };
            var vm = Create(service);
            var run = vm.RunPreflightAsync();
            await service.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(vm.IsPreflighting);
            Assert.False(vm.CanRelocate);

            vm.TargetFolder = "new-folder";
            pending.SetResult(new RelocatePreflightResult { OkToRelocate = true });
            await run;
            Assert.False(vm.CanRelocate);
            Assert.True(vm.CanPreflight);

            await vm.RunPreflightAsync();
            Assert.True(vm.CanRelocate);
            vm.CopyIgnoredFiles = true;
            Assert.False(vm.CanRelocate);
        });

    [Fact]
    public Task Push_CancelReleasesBusyStateAndSuccessfulRetryRechecksSource() =>
        StaDispatcher.RunAsync(async () =>
        {
            var service = new Relocation();
            var vm = Create(service);
            await vm.RunPreflightAsync();
            Assert.True(vm.HasNeedsPush);
            var push = vm.PushSourceAsync();
            vm.Cancel();
            await push;
            Assert.Contains("cancelled", vm.PreflightSummary);
            Assert.False(vm.IsPreflighting);
            Assert.False(vm.CanRelocate);

            service.PushSucceeds = true;
            service.Preflight = _ => Task.FromResult(new RelocatePreflightResult { OkToRelocate = true });
            await vm.PushSourceAsync();
            Assert.True(vm.CanRelocate);
            Assert.False(vm.HasNeedsPush);

            await vm.RunRelocateAsync();
            Assert.False(vm.PortfolioMutated);
            Assert.Contains("Clone failed", vm.StatusMessage);
            Assert.True(vm.CanClose);
        });

    private static RelocateProjectViewModel Create(Relocation service) =>
        new(new ProjectOverview { Id = "example", LocalPath = Path.Combine(Path.GetTempPath(), "example") },
            [new RepoStore { Id = "local", Type = "local", Root = Path.GetTempPath() }], service);

    private sealed class Relocation : IRelocateProjectService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<CancellationToken, Task<RelocatePreflightResult>> Preflight { get; set; } =
            _ => Task.FromResult(new RelocatePreflightResult { NeedsPush = true });
        public bool PushSucceeds { get; set; }

        public Task<RelocatePreflightResult> PreflightAsync(RelocateRequest request, CancellationToken ct)
        {
            Started.TrySetResult();
            return Preflight(ct);
        }

        public async Task<RelocateStepUpdate> PushSourceAsync(RelocateRequest request, CancellationToken ct)
        {
            if (!PushSucceeds) await Task.Delay(Timeout.Infinite, ct);
            return new(RelocateStep.Preflight, RelocateStepState.Done, "Pushed", null);
        }

        public Task<RelocateResult> RelocateAsync(RelocateRequest request, IProgress<RelocateStepUpdate>? progress, CancellationToken ct)
            => Task.FromResult(new RelocateResult { FailedStep = RelocateStep.CloneOrigin, ErrorMessage = "Clone failed" });
    }
}
