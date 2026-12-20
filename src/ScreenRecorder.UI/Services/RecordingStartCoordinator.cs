// SPDX-License-Identifier: AGPL-3.0-or-later
using ScreenRecorder.UI.Localization;
using System.Diagnostics;
using System.Text.Json;
using ScreenRecorder.Core.Enums;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Infrastructure.IPC;
using ScreenRecorder.UI.Preflight;

namespace ScreenRecorder.UI.Services;

/// <summary>
/// A timed-out IPC reply does not cancel recorder startup. Keep settings locked
/// until the recorder reports a definitive state, so recording cannot continue
/// after the UI has incorrectly declared startup failed.
/// </summary>
internal static class RecordingStartCoordinator
{
    public static async Task<IpcResponse> StartAsync(
        NamedPipeIpcClient client,
        RecordingConfiguration configuration,
        int startTimeoutMs,
        Func<bool> recorderExited,
        TimeSpan? confirmationTimeout = null,
        CancellationToken cancellationToken = default,
        Action<RecordingPreparationState>? reportState = null,
        string command = "StartRecording")
    {
        if (command is not ("StartRecording" or "ResumeRecording")) throw new ArgumentOutOfRangeException(nameof(command));
        IpcResponse Finish(IpcResponse result)
        {
            reportState?.Invoke(result.StatusUnconfirmed ? RecordingPreparationState.Unconfirmed :
                result.Success ? RecordingPreparationState.Started : RecordingPreparationState.Failed);
            return result;
        }
        reportState?.Invoke(RecordingPreparationState.Preparing);
        var response = await SendWithHardTimeoutAsync(
            client,
            command,
            configuration,
            startTimeoutMs,
            cancellationToken);
        if (!response.TimedOut)
        {
            return Finish(response);
        }
        reportState?.Invoke(RecordingPreparationState.Confirming);

        // The server handles lifecycle commands serially. A telemetry reply
        // therefore arrives only after the timed-out StartRecording has ended.
        var confirmationLimit = confirmationTimeout ?? TimeSpan.FromSeconds(30);
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (recorderExited())
            {
                return Finish(new IpcResponse
                {
                    Success = false,
                    ErrorMessage = LanguageManager.Instance["RecorderExitedAtStart"]
                });
            }

            var remaining = confirmationLimit - stopwatch.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                return Finish(new IpcResponse { StatusUnconfirmed = true });
            }

            var telemetryTimeoutMs = (int)Math.Clamp(
                remaining.TotalMilliseconds,
                1,
                1500);
            var telemetryResponse = await SendWithHardTimeoutAsync(
                client,
                "GetTelemetry",
                new { },
                telemetryTimeoutMs,
                cancellationToken);
            if (telemetryResponse.Success &&
                !string.IsNullOrWhiteSpace(telemetryResponse.ErrorMessage))
            {
                RecorderTelemetry? telemetry = null;
                try
                {
                    telemetry = JsonSerializer.Deserialize<RecorderTelemetry>(
                        telemetryResponse.ErrorMessage);
                }
                catch (JsonException)
                {
                    // A malformed response is not proof that recording failed.
                }

                if (telemetry is not null)
                {
                    if (telemetry.State == RecordingState.Recording ||
                        command == "StartRecording" && telemetry.State == RecordingState.Paused)
                    {
                        return Finish(new IpcResponse
                        {
                            Success = true,
                            SessionId = telemetry.SessionId
                        });
                    }

                    if (telemetry.State is RecordingState.Failed or RecordingState.Idle or
                        RecordingState.Completed or RecordingState.Interrupted or RecordingState.Recoverable ||
                        command == "ResumeRecording" && telemetry.State == RecordingState.Paused)
                    {
                        return Finish(new IpcResponse
                        {
                            Success = false,
                            ErrorMessage = telemetry.LastError ?? LanguageManager.Instance["RecorderNotStarted"]
                        });
                    }
                }
            }

            await Task.Delay(100, cancellationToken);
        }
    }

    private static async Task<IpcResponse> SendWithHardTimeoutAsync(
        NamedPipeIpcClient client,
        string messageType,
        object payload,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        var boundedTimeoutMs = Math.Max(1, timeoutMs);
        try
        {
            return await client.SendCommandAsync(
                    messageType,
                    payload,
                    boundedTimeoutMs,
                    cancellationToken)
                .WaitAsync(
                    TimeSpan.FromMilliseconds(boundedTimeoutMs),
                    cancellationToken);
        }
        catch (TimeoutException)
        {
            return new IpcResponse
            {
                Success = false,
                TimedOut = true,
                ErrorMessage = LanguageManager.Instance.GetFormatted("RecorderCommandTimeout", messageType, boundedTimeoutMs)
            };
        }
    }
}
