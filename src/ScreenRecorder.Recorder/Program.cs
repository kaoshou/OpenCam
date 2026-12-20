// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ScreenRecorder.Core.Enums;
using ScreenRecorder.Core.Interfaces;
using ScreenRecorder.Core.Models;
using ScreenRecorder.Core.State;
using ScreenRecorder.Infrastructure.Diagnostics;
using ScreenRecorder.Infrastructure.IPC;
using ScreenRecorder.Infrastructure.Logging;
using ScreenRecorder.Infrastructure.Session;
using ScreenRecorder.Infrastructure.Storage;
using ScreenRecorder.Media.Probe;
using ScreenRecorder.Media.Remux;
using ScreenRecorder.Recorder.Services;
using Serilog;

namespace ScreenRecorder.Recorder;

public class Program
{
    public static async Task<int> Main(string[] args)
    {
        var appDataDir = Path.Combine(
            UserDataPaths.LocalApplicationData,
            "ScreenRecorder", 
            "Logs");
        
        Log.Logger = LoggingConfiguration.CreateGlobalLogger(appDataDir);
        Log.Information("=== ScreenRecorder.Recorder 主行程啟動 ===");

        AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
        {
            Log.Fatal(e.ExceptionObject as Exception, "未處理的全域例外 UnhandledException");
        };

        TaskScheduler.UnobservedTaskException += (sender, e) =>
        {
            Log.Error(e.Exception, "未觀察到的非同步任務例外 UnobservedTaskException");
            e.SetObserved();
        };

        try
        {
            var bootstrap = await RecorderBootstrap.ReadAsync(args);
            var services = new ServiceCollection();
            ConfigureServices(services);
            using var serviceProvider = services.BuildServiceProvider();

            var orchestrator = serviceProvider.GetRequiredService<RecordingOrchestrator>();
            var displayService = serviceProvider.GetRequiredService<IDisplayService>();
            await using var linuxSourceSelection = OperatingSystem.IsLinux()
                ? new LinuxSourceSelectionService(serviceProvider.GetRequiredService<RecordingCaptureLease>(),
                    () => orchestrator.CurrentState is RecordingState.Idle or RecordingState.Completed or RecordingState.Failed,
                    ct => ScreenRecorder.Platform.Linux.LinuxPortalSources.Shared.PrepareAsync(
                        ScreenRecorder.Platform.Linux.LinuxDesktopCatalog.RuntimeRoot,ct)) : null;
            var mediaExecutable = ScreenRecorder.Media.FFmpeg.FFmpegDiscovery.FindFFmpegExecutable();
            var mediaBackend = ProjectMediaBackend.Create(OperatingSystem.IsWindows()
                ? System.Runtime.InteropServices.OSPlatform.Windows : OperatingSystem.IsMacOS()
                    ? System.Runtime.InteropServices.OSPlatform.OSX : System.Runtime.InteropServices.OSPlatform.Linux,
                mediaExecutable, Path.Combine(AppContext.BaseDirectory, "OpenCam.ProjectAudio"));
            IRecordingContentExporter? contentExporter = mediaBackend is not null
                ? new ProjectFfmpegExporter(mediaBackend.CreateProcess()) : null;
            await using var projects = new ProjectRecordingCoordinator(orchestrator,
                new ScreenRecorder.Infrastructure.Projects.JsonProjectStore(), new ProjectSourceProbe(), contentExporter,
                mediaBackend is null ? null : options => new ProjectGifExporter(mediaBackend.CreateProcess(), options),
                mediaBackend is null ? null : options => new ProjectFfmpegExporter(mediaBackend.CreateProcess(), options),
                mediaBackend is null ? null : mediaBackend.CreateProcess);
            await using var projectWaveforms = mediaBackend is not null
                ? new ProjectWaveformService(projects, mediaBackend.CreateProcess())
                : null;
            await using var projectFrames = mediaBackend is not null
                ? new ProjectFrameService(projects, mediaBackend.CreateProcess())
                : null;
            var previewDecoder = mediaBackend?.CreateAudio is not null
                ? new ScreenRecorder.Media.Projects.ProjectPreviewDecoder(
                    mediaBackend.CreateStreamingProcess, mediaBackend.CreateAudio) : null;
            await using var projectPreview = previewDecoder is not null
                ? new ProjectPreviewCoordinator(projects, previewDecoder.PlayConfiguredAsync) : null;
            var projectDispatcher = new ProjectIpcDispatcher(projects, projectWaveforms, projectFrames, projectPreview);
            var preflightFactory = new PreflightAudioCaptureFactory(
                (IPreflightAudioPlatformProvider)serviceProvider.GetRequiredService<IFFmpegPlatformProvider>());
            await using var preflight = new PreflightCoordinator(serviceProvider.GetRequiredService<RecordingCaptureLease>(), () =>
            {
                if (mediaBackend is null) throw new FileNotFoundException("Audio media backend unavailable.");
                var probe = new ScreenRecorder.Media.Preflight.PreflightAudioProbe(
                    mediaBackend.CreateProcess, mediaBackend.CreateStreamingProcess);
                return new PreflightAudioSession(preflightFactory.Create, PreflightAudioIdentity.Read,
                    () => new(), probe.ValidateAsync, (storage, duration) => new(storage.OpenRead,
                        mediaBackend.CreateAudio ?? throw new IOException("Audio playback output unavailable."),
                        mediaBackend.CreateStreamingProcess, duration));
            });
            await using var preflightDispatcher = new PreflightIpcDispatcher(preflight, configuration =>
                JsonSerializer.Serialize(displayService.GetMonitors()) + "\n" + PreflightAudioIdentity.Read(configuration) + "\n" +
                JsonSerializer.Serialize(new { configuration.CaptureSource, configuration.MonitorIndex, configuration.Region,
                    configuration.WindowsCaptureMode, configuration.Fps, configuration.AudioSource,
                    configuration.MicrophoneDeviceId, configuration.SystemAudioDeviceId, configuration.EncoderType,
                    configuration.VideoQualityPreset, configuration.AudioBitrateKbps }));

            var pipeName = NamedPipeConstants.PipeBaseName;
            var pipeIndex = Array.IndexOf(args, "--pipe");
            if (pipeIndex >= 0 && pipeIndex < args.Length - 1)
            {
                pipeName = args[pipeIndex + 1];
            }

            var cts = new CancellationTokenSource();
            AppDomain.CurrentDomain.ProcessExit += (s, e) =>
            {
                cts.Cancel();
            };

            await using var ipcServer = new NamedPipeIpcServer(pipeName, bootstrap.Key, async message =>
            {
                if (message.MessageType != "GetAudioLevels")
                {
                    Log.Debug("收到 IPC 訊息: {MessageType}", message.MessageType);
                }

                try
                {
                    if (LinuxSourceSelectionService.IsCommand(message.MessageType)) {
                        if (linuxSourceSelection is null) return new IpcResponse { Success=false,ErrorMessage="This desktop does not use Linux source selection." };
                        return await linuxSourceSelection.DispatchAsync(message);
                    }
                    if (PreflightIpcDispatcher.IsCommand(message.MessageType))
                        return await preflightDispatcher.DispatchAsync(message);
                    if (ProjectIpcDispatcher.IsProjectCommand(message.MessageType))
                        return await projectDispatcher.DispatchAsync(message);
                    if (projects.Current is not null && message.MessageType is
                        "StartRecording" or "PauseRecording" or "ResumeRecording" or "StopRecording" or "UpdatePausedConfiguration")
                        return new IpcResponse { Success = false, ErrorMessage = "Use the open project's recording controls." };
                    switch (message.MessageType)
                    {
                        case "Ping":
                            return new IpcResponse { Success = true };

                        case "Shutdown":
                            Log.Information("收到 UI 的 Shutdown 訊息，即將正常結束 Recorder 行程");
                            _ = Task.Run(async () =>
                            {
                                await Task.Delay(200);
                                cts.Cancel();
                            });
                            return new IpcResponse { Success = true };

                        case "GetMonitors":
                            var monitors = displayService.GetMonitors();
                            return new IpcResponse 
                            { 
                                Success = true, 
                                ErrorMessage = JsonSerializer.Serialize(monitors) 
                            };

                        case "StartRecording":
                            var config = JsonSerializer.Deserialize<RecordingConfiguration>(message.PayloadJson) ?? new RecordingConfiguration();
                            var (startSuccess, startError, sessionId) = await orchestrator.StartRecordingAsync(config);
                            return new IpcResponse
                            {
                                Success = startSuccess,
                                ErrorMessage = startError,
                                SessionId = sessionId
                            };

                        case "PauseRecording":
                            var (pauseSuccess, pauseError) = await orchestrator.PauseRecordingAsync();
                            return new IpcResponse
                            {
                                Success = pauseSuccess,
                                ErrorMessage = pauseError
                            };

                        case "ResumeRecording":
                            var (resumeSuccess, resumeError) = await orchestrator.ResumeRecordingAsync();
                            return new IpcResponse
                            {
                                Success = resumeSuccess,
                                ErrorMessage = resumeError
                            };
                        case "UpdatePausedConfiguration":
                            var updateConfig = JsonSerializer.Deserialize<RecordingConfiguration>(message.PayloadJson);
                            if (updateConfig != null)
                            {
                                var (updateSuccess, updateError) =
                                    await orchestrator.UpdatePausedConfigurationAsync(updateConfig);
                                return new IpcResponse
                                {
                                    Success = updateSuccess,
                                    ErrorMessage = updateError
                                };
                            }
                            return new IpcResponse { Success = false, ErrorMessage = "Invalid Payload" };

                        case "SetLiveMix":
                            var mix = JsonSerializer.Deserialize<LiveMix>(message.PayloadJson);
                            var actual = mix == null ? null : await orchestrator.SetLiveMixAsync(mix, cts.Token);
                            return new IpcResponse { Success = actual != null,
                                ErrorMessage = actual == null ? "mix_unconfirmed" : null,
                                DataJson = actual == null ? null : JsonSerializer.Serialize(actual) };

                        case "GetTelemetry":
                            var telemetry = orchestrator.GetTelemetry();
                            return new IpcResponse
                            {
                                Success = true,
                                ErrorMessage = JsonSerializer.Serialize(telemetry)
                            };

                        case "GetAudioLevels":
                            return new IpcResponse
                            {
                                Success = true,
                                ErrorMessage = JsonSerializer.Serialize(
                                    orchestrator.GetAudioLevels(DateTimeOffset.UtcNow))
                            };

                        case "StopRecording":
                            var (stopSuccess, stopError, finalFilePath) = await orchestrator.StopRecordingAsync("UI 請求停止錄影");
                            return new IpcResponse
                            {
                                Success = stopSuccess,
                                ErrorMessage = stopError,
                                SessionId = finalFilePath
                            };

                        default:
                            return new IpcResponse { Success = false, ErrorMessage = "Unknown MessageType" };
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "處理 IPC 訊息時發生例外: {MessageType}", message.MessageType);
                    return new IpcResponse { Success = false, ErrorMessage = ex.Message };
                }
            }, bootstrap.ParentPid);
            await using var mediaServer = new NamedPipeIpcServer(pipeName + "-frames", bootstrap.Key,
                message => message.MessageType == "GetPreflightFrame"
                    ? preflightDispatcher.DispatchMediaAsync(message) : projectDispatcher.DispatchMediaAsync(message), bootstrap.ParentPid);
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(bootstrap.Key);

            ipcServer.Start();
            mediaServer.Start();
            Log.Information("IPC Server 已啟動，等待 UI 連線... Pipe: {PipeName}", pipeName);

            // 監聽父行程 PID，確保 UI 意外關閉或被 End Task 時 Recorder 自動收尾退出，不殘留背景進程
            var parentPidIndex = Array.IndexOf(args, "--parent-pid");
            if (parentPidIndex >= 0 && parentPidIndex < args.Length - 1 && int.TryParse(args[parentPidIndex + 1], out var parentPid))
            {
                try
                {
                    var parentProc = System.Diagnostics.Process.GetProcessById(parentPid);
                    parentProc.EnableRaisingEvents = true;
                    parentProc.Exited += (s, e) =>
                    {
                        Log.Information("監聽到父行程 UI (PID: {Pid}) 結束，Recorder 進行安全清理並退出", parentPid);
                        cts.Cancel();
                    };
                    Log.Information("已成功綁定守護父行程 (PID: {Pid})", parentPid);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "無法監聽父行程 PID {ParentPid}，可能父行程已先退出", parentPid);
                    cts.Cancel();
                }
            }

            if (args.Contains("--milestone2"))
            {
                Log.Information("Milestone 2 模式: 執行自動化測試 5 秒後結束");
                await Task.Delay(5000, cts.Token);
            }
            else
            {
                Log.Information("Milestone 2 模式: 自檢完成，進入常駐等待");
                try
                {
                    await Task.Delay(Timeout.Infinite, cts.Token);
                }
                catch (OperationCanceledException) { }
            }

            if (orchestrator.CurrentState == RecordingState.Recording ||
                projects.Current is not null && orchestrator.CurrentState == RecordingState.Paused)
            {
                Log.Warning("行程退出時偵測到錄影仍在進行，正在執行緊急停止並安全保存工作檔...");
                await orchestrator.StopRecordingAsync("主控行程或父行程關閉");
            }

            Log.Information("=== ScreenRecorder.Recorder 正常退出 ===");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "ScreenRecorder.Recorder 發生致命啟動例外");
            return 1;
        }
        finally
        {
            await Log.CloseAndFlushAsync();
        }
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IRecordingStateMachine, RecordingStateMachine>();
        services.AddSingleton<IStorageService, StorageService>();
        services.AddSingleton<IRecordingSessionStore, JsonRecordingSessionStore>();
        services.AddSingleton<IDiskSpaceMonitor, DiskSpaceMonitor>();
        services.AddSingleton<IStreamCopyRemuxer, StreamCopyRemuxer>();
        services.AddSingleton<IMediaProbeService, MediaFileProbe>();
        services.AddSingleton<IEncoderSelectionService>(sp => OperatingSystem.IsLinux()
            ? new ScreenRecorder.Platform.Linux.LinuxEncoderSelectionService()
            : new ScreenRecorder.Media.Encoders.FFmpegEncoderDetector(sp.GetRequiredService<IFFmpegPlatformProvider>()));
        services.AddSingleton<IRecordingEngineFactory, RecordingEngineFactory>();
        services.AddSingleton<RecordingCaptureLease>();
        services.AddSingleton<PreflightCaptureFactory>();
        services.AddSingleton<RecordingOrchestrator>();

        if (OperatingSystem.IsWindows())
        {
            services.AddSingleton<IDisplayService, ScreenRecorder.Platform.Windows.Display.WindowsDisplayService>();
            services.AddSingleton<IDisplayChangeMonitor, ScreenRecorder.Platform.Windows.Display.WindowsDisplayChangeMonitor>();
            services.AddSingleton<ICursorHighlightService, ScreenRecorder.Platform.Windows.Cursor.WindowsCursorHighlightService>();
            services.AddSingleton<IAudioDeviceService, ScreenRecorder.Platform.Windows.Audio.WindowsAudioDeviceService>();
            services.AddSingleton<IFFmpegPlatformProvider, ScreenRecorder.Platform.Windows.WindowsFFmpegProvider>();
            services.AddSingleton<ScreenRecorder.Platform.Windows.Capture.IDxgiOutputCatalog, ScreenRecorder.Platform.Windows.Capture.DxgiOutputCatalog>();
            services.AddSingleton<ScreenRecorder.Media.Capture.ICaptureHealthMonitor, ScreenRecorder.Platform.Windows.Capture.WindowsCaptureHealthMonitor>();
            services.AddSingleton<ScreenRecorder.Media.Capture.ICapturePlanProvider>(sp =>
                new ScreenRecorder.Platform.Windows.Capture.WindowsGraphicsCapturePlan(
                new ScreenRecorder.Platform.Windows.Capture.WindowsCapturePlanProvider(
                    (ScreenRecorder.Platform.Windows.WindowsFFmpegProvider)sp.GetRequiredService<IFFmpegPlatformProvider>(),
                    sp.GetRequiredService<ScreenRecorder.Platform.Windows.Capture.IDxgiOutputCatalog>(),
                    sp.GetRequiredService<IDisplayService>().GetMonitors,
                    token => new ScreenRecorder.Platform.Windows.Capture.DdagrabCapabilityProbe().IsAvailableAsync(
                        ScreenRecorder.Media.FFmpeg.FFmpegDiscovery.FindFFmpegExecutable()
                            ?? throw new FileNotFoundException("FFmpeg not found."), token)),
                    token => ScreenRecorder.Platform.Windows.Capture.WindowsGraphicsCapturePlan.ProbeAsync(
                        ScreenRecorder.Media.FFmpeg.FFmpegDiscovery.FindFFmpegExecutable()
                            ?? throw new FileNotFoundException("FFmpeg not found."), token)));
            services.AddSingleton<ISystemAudioLoopbackCapture, ScreenRecorder.Platform.Windows.Audio.WindowsWasapiLoopbackCapture>();
            services.AddSingleton<IMicrophoneLevelObserver, ScreenRecorder.Platform.Windows.Audio.WindowsMicrophoneLevelObserver>();
        }
        else if (OperatingSystem.IsMacOS())
        {
            services.AddSingleton<IDisplayService, ScreenRecorder.Platform.macOS.MacOsDisplayService>();
            services.AddSingleton<IDisplayChangeMonitor, ScreenRecorder.Platform.macOS.MacOsDisplayChangeMonitor>();
            services.AddSingleton<ICursorHighlightService, ScreenRecorder.Platform.macOS.MacOsCursorHighlightService>();
            services.AddSingleton<IAudioDeviceService, ScreenRecorder.Platform.macOS.MacOsAudioDeviceService>();
            services.AddSingleton<IFFmpegPlatformProvider, ScreenRecorder.Platform.macOS.MacOsFFmpegProvider>();
            services.AddSingleton<ISystemAudioLoopbackCapture, ScreenRecorder.Platform.macOS.MacOsAudioLoopbackCapture>();
            services.AddSingleton<IMicrophoneCapture, ScreenRecorder.Platform.macOS.MacOsMicrophoneCapture>();
        }
        else if (OperatingSystem.IsLinux())
        {
            if(ScreenRecorder.Platform.Linux.LinuxX11InputPolicy.IsX11)
                services.AddSingleton<ICursorHighlightService, ScreenRecorder.Platform.Linux.LinuxX11PointerOverlay>();
            services.AddSingleton<IDisplayService, ScreenRecorder.Platform.Linux.LinuxDesktopCatalog>();
            services.AddSingleton<IAudioDeviceService, ScreenRecorder.Platform.Linux.LinuxDesktopCatalog>();
            services.AddSingleton<IFFmpegPlatformProvider, ScreenRecorder.Platform.Linux.LinuxFFmpegProvider>();
        }
        else throw new PlatformNotSupportedException("This operating system is not supported.");
    }
}
