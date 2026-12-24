// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using System.Diagnostics;
using ScreenRecorder.Core.Enums;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Infrastructure.IPC;
using ScreenRecorder.UI.Services;
using ScreenRecorder.UI.ViewModels;
using ScreenRecorder.UI.Preflight;

namespace ScreenRecorder.Media.Tests;

public class RecordingStartCoordinatorTests
{
    private static readonly byte[] IpcKey = AuthenticatedIpc.CreateKey();
    [Fact]
    public async Task StartupBeyondInitialIpcDeadline_RemainsLockedAndDoesNotResend()
    {
        var pipeName = "OcSt" + Guid.NewGuid().ToString("N")[..10];
        var state = RecordingState.Idle;
        var starts = 0;
        await using var server = new NamedPipeIpcServer(pipeName, IpcKey, async message =>
        {
            if (message.MessageType == "StartRecording")
            {
                Interlocked.Increment(ref starts);
                await Task.Delay(800);
                state = RecordingState.Recording;
                return new IpcResponse { Success = true, SessionId = "session-1" };
            }

            return TelemetryResponse(state);
        });
        server.Start();
        await using var client = new NamedPipeIpcClient(pipeName, IpcKey);

        var states = new List<RecordingPreparationState>();
        var pending = RecordingStartCoordinator.StartAsync(
            client, new RecordingConfiguration(), 250, () => false, reportState: states.Add);

        await Task.Delay(400);
        Assert.False(pending.IsCompleted);
        Assert.False(MainViewModel.CanEditRecordingSettingsForState(false, false, true));
        var result = await pending;

        Assert.True(result.Success);
        Assert.Equal("session-1", result.SessionId);
        Assert.Equal(1, starts);
        Assert.Equal(new[] { RecordingPreparationState.Preparing, RecordingPreparationState.Confirming,
            RecordingPreparationState.Started }, states);
    }

    [Fact]
    public async Task TimedOutStart_ConfirmsFailureInsteadOfGuessing()
    {
        var pipeName = "OcSt" + Guid.NewGuid().ToString("N")[..10];
        var state = RecordingState.Idle;
        await using var server = new NamedPipeIpcServer(pipeName, IpcKey, async message =>
        {
            if (message.MessageType == "StartRecording")
            {
                await Task.Delay(800);
                state = RecordingState.Failed;
                return new IpcResponse { Success = false, ErrorMessage = "encoder failed" };
            }

            return TelemetryResponse(state, "encoder failed");
        });
        server.Start();
        await using var client = new NamedPipeIpcClient(pipeName, IpcKey);

        var result = await RecordingStartCoordinator.StartAsync(
            client, new RecordingConfiguration(), 250, () => false);

        Assert.False(result.Success);
        Assert.Contains("encoder failed", result.ErrorMessage);
    }

    [Fact]
    public async Task UnresponsiveRecorder_ReturnsUnconfirmedWithoutDeclaringFailure()
    {
        var pipeName = "OcSt" + Guid.NewGuid().ToString("N")[..10];
        // Remain unresponsive until the assertion completes. A fixed sleep could
        // expire before the test's timeout continuation ran on a busy runner.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new NamedPipeIpcServer(pipeName, IpcKey, async _ =>
        {
            await release.Task;
            return new IpcResponse { Success = true, SessionId = "session-1" };
        });
        server.Start();
        await using var client = new NamedPipeIpcClient(pipeName, IpcKey);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var states = new List<RecordingPreparationState>();
            var result = await RecordingStartCoordinator.StartAsync(
                client, new RecordingConfiguration(), 150, () => false,
                confirmationTimeout: TimeSpan.FromMilliseconds(150), reportState: states.Add)
                .WaitAsync(TimeSpan.FromSeconds(3));

            Assert.False(result.Success);
            Assert.True(result.StatusUnconfirmed);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1));
            Assert.Equal(RecordingPreparationState.Unconfirmed, states.Last());
        }
        finally { release.TrySetResult(); }
    }

    private static IpcResponse TelemetryResponse(RecordingState state, string? error = null) =>
        new()
        {
            Success = true,
            ErrorMessage = JsonSerializer.Serialize(new RecorderTelemetry
            {
                State = state,
                SessionId = "session-1",
                LastError = error
            })
        };
}
