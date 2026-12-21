using System.Text.Json;
using Avalonia.Controls;
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.Projects;
using ScreenRecorder.Recorder.Services;

namespace ScreenRecorder.Media.Tests;

public partial class RecordingEncoderLifecycleTests
{
    [Fact]
    public async Task SameExportOperationCannotBeReusedWithDifferentLanguagePolicy()
    {
        await using var scope = new RecordingScope();
        await using var coordinator = new ProjectRecordingCoordinator(scope.Recorder, new JsonProjectStore(),
            new ProjectProbeStub(), new WebPlayerExportTests.VideoFixtureExporter(false));
        Assert.True((await coordinator.CreateAsync(scope.Configuration.OutputDirectory, "language identity")).Success);
        Assert.True((await coordinator.StartAsync(scope.Configuration, Guid.NewGuid())).Success);
        Assert.True((await coordinator.PauseAsync(Guid.NewGuid())).Success);
        var operation = Guid.NewGuid();
        var revision = coordinator.Current!.Revision;
        var english = new ScreenRecorder.Core.Models.WebPlayerLanguageOptions { EnabledLanguages = ["en"] };
        Assert.True((await coordinator.ExportAsync(scope.Configuration.OutputDirectory, revision, operation,
            webPlayer: true, webPlayerLanguages: english)).Success);
        await UntilAsync(() => coordinator.ExportStatus?.State == RecordingExportState.Succeeded);
        var repeated = await coordinator.ExportAsync(scope.Configuration.OutputDirectory, revision, operation,
            webPlayer: true, webPlayerLanguages: english);
        Assert.True(repeated.Success);
        var changed = await coordinator.ExportAsync(scope.Configuration.OutputDirectory, revision, operation,
            webPlayer: true, webPlayerLanguages: new() { EnabledLanguages = ["ja"] });
        Assert.False(changed.Success);
        Assert.Contains("Operation ID", changed.ErrorCode);
        await coordinator.FinishAsync(Guid.NewGuid());
    }
}

public sealed class WebPlayerExportTests
{
    [Fact]
    public async Task CompactWebExportInsideLegacyProjectLeavesRoomForMediaAndJoinFiles()
    {
        var root = Directory.CreateTempSubdirectory("oc-web-");
        try
        {
            const string title = "錄影專案 2026-12-18 13.58.33";
            var legacy = Directory.CreateDirectory(Path.Combine(root.FullName,
                "OpenCam-錄影專案 2026-12-18 13-58-33-20261218-135857-8e54b78792f04afa95ecd48de0e0af33"));
            await using var owner = await new JsonProjectStore().CreateAsync(root.FullName, title);
            var p = Fixture() with { ProjectId = owner.Current.ProjectId, Name = title };
            var exporter = new ProjectWebPlayerExporter(new VideoFixtureExporter(false));
            var result = await exporter.ExportAsync(owner, p, legacy.FullName, Guid.NewGuid(), new Progress<double>(), default);
            Assert.True(result.Success, result.Error);
            var folder = Path.GetDirectoryName(result.FinalPath)!;
            Assert.Equal(legacy.Name, Directory.GetParent(folder)!.Name);
            Assert.Matches(@"^Web-\d{8}-\d{4}$", Path.GetFileName(folder));
            // 57 characters for the user's storage root including OpenCam Recordings.
            var windowsLength = 57 + 1 + legacy.Name.Length + 1 + Path.GetFileName(folder).Length;
            Assert.InRange(windowsLength + 1 + 60, 1, 259);
            Assert.Equal(3, Directory.GetFiles(folder).Length);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("ja")]
    [InlineData("zh-CN")]
    public async Task WebExportSnapshotsEnabledLanguages(string language)
    {
        var root = Directory.CreateTempSubdirectory("opencam-web-languages-");
        try
        {
            await using var owner = await new JsonProjectStore().CreateAsync(root.FullName, "Languages");
            var options = new ScreenRecorder.Core.Models.WebPlayerLanguageOptions
                { EnabledLanguages = [language], DefaultLanguage = language };
            var exporter = new ProjectWebPlayerExporter(new VideoFixtureExporter(false), options);
            options.EnabledLanguages[0] = "en";
            var result = await exporter.ExportAsync(owner, Fixture(), root.FullName, Guid.NewGuid(), new Progress<double>(), default);
            Assert.True(result.Success, result.Error);
            var script = await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(result.FinalPath)!, "opencam-player.js"));
            using var doc = JsonDocument.Parse(script[(script.IndexOf(" = ", StringComparison.Ordinal) + 3)..].Trim().TrimEnd(';'));
            var policy = doc.RootElement.GetProperty("uiLanguages");
            Assert.Equal(language, policy.GetProperty("defaultLanguage").GetString());
            Assert.Equal(language, Assert.Single(policy.GetProperty("enabledLanguages").EnumerateArray()).GetString());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task WebExportEmbedsProjectSubtitlesAndRejectsChangedAssets()
    {
        var root = Directory.CreateTempSubdirectory("opencam-web-subtitles-");
        try
        {
            await using var owner = await new JsonProjectStore().CreateAsync(root.FullName, "字幕");
            var path = Path.Combine(root.FullName, "zh-TW.srt");
            await File.WriteAllTextAsync(path, "1\n00:00:01,000 --> 00:00:02,000\n教材 </script>");
            ProjectSubtitleTrack track;
            await using (var input = File.OpenRead(path)) track = await ProjectSubtitleStore.ImportAsync(owner, input, "zh-TW.srt", "zh-TW");
            await File.WriteAllTextAsync(path, "1\n00:00:00,500 --> 00:00:02,500\nLesson");
            ProjectSubtitleTrack english;
            await using (var input = File.OpenRead(path)) english = await ProjectSubtitleStore.ImportAsync(owner, input, "en.srt", "en");
            var p = Fixture() with { ProjectId = owner.Current.ProjectId, SchemaVersion = 4,
                Subtitles = new([track, english], track.Id) };
            var exporter = new ProjectWebPlayerExporter(new VideoFixtureExporter(false));
            var result = await exporter.ExportAsync(owner, p, root.FullName, Guid.NewGuid(), new Progress<double>(), default);
            Assert.True(result.Success, result.Error);
            var folder = Path.GetDirectoryName(result.FinalPath)!;
            Assert.Equal(3, Directory.GetFiles(folder).Length);
            var script = await File.ReadAllTextAsync(Path.Combine(folder, "opencam-player.js"));
            Assert.DoesNotContain("</script>", script);
            using var doc = JsonDocument.Parse(script[(script.IndexOf(" = ", StringComparison.Ordinal) + 3)..].Trim().TrimEnd(';'));
            Assert.True(doc.RootElement.TryGetProperty("subtitles", out var data) && data.ValueKind == JsonValueKind.Object);
            Assert.Equal(track.Id.ToString(), data.GetProperty("defaultTrackId").GetString());
            Assert.Contains("id=\"secondary-language\"", await File.ReadAllTextAsync(Path.Combine(folder, "index.html")));
            Assert.Equal(2, data.GetProperty("tracks").GetArrayLength());
            var translated = data.GetProperty("tracks")[1];
            Assert.Equal(english.Id.ToString(), translated.GetProperty("id").GetString());
            Assert.Equal("Lesson", translated.GetProperty("cues")[0].GetProperty("text").GetString());
            Assert.Equal(0.5, translated.GetProperty("cues")[0].GetProperty("start").GetDouble());
            var cue = data.GetProperty("tracks")[0].GetProperty("cues")[0];
            Assert.Equal(1, cue.GetProperty("start").GetDouble());
            Assert.Equal(2, cue.GetProperty("end").GetDouble());
            Assert.Equal("教材 </script>", cue.GetProperty("text").GetString());
            await File.AppendAllTextAsync(Path.Combine(owner.ProjectDirectory, track.RelativePath), "changed");
            await Assert.ThrowsAsync<InvalidDataException>(() => exporter.ExportAsync(owner, p, root.FullName,
                Guid.NewGuid(), new Progress<double>(), default));
            Assert.Single(Directory.GetFiles(root.FullName, "index.html", SearchOption.AllDirectories));
        }
        finally { root.Delete(true); }
    }

    internal static RecordingProject Fixture()
    {
        var id = Guid.NewGuid();
        return new() { ProjectId = Guid.NewGuid(), Name = "教材 <測試>", Sessions = ["s"],
            Sources = [new() { Id = id, SessionId = "s", RelativePath = "sources/test.mkv", FileSize = 10,
                Sha256 = new string('A', 64), Width = 640, Height = 480, VideoCodec = "h264",
                Timing = new(new(1, 1000), 0, 10000) }],
            Clips = [new() { Id = Guid.NewGuid(), SourceId = id, Name = "第二章 </script>", InPts = 3000, OutPts = 5500 },
                new() { Id = Guid.NewGuid(), SourceId = id, Name = "第一章", InPts = 0, OutPts = 1000 }] };
    }

    [Fact]
    public void DataUsesEditedOrderAndTimingAndEscapesScriptContent()
    {
        var project = Fixture();
        var data = ProjectWebPlayerDocument.CreateData(project);
        Assert.Equal("opencam.web-player", data.Format);
        Assert.Equal(1, data.SchemaVersion);
        Assert.Equal("https://github.com/kaoshou/OpenCam", data.Generator.ProjectUrl);
        Assert.Equal("media.mp4", data.Media);
        Assert.Equal("index.html", data.Entry);
        Assert.Equal(0, data.Chapters[0].Start);
        Assert.Equal(2.5, data.Chapters[0].End);
        Assert.Equal(2.5, data.Chapters[1].Start);
        Assert.Equal(3.5, data.Chapters[1].End);
        Assert.Equal("第二章 </script>", data.Chapters[0].Title);
        var script = ProjectWebPlayerDocument.CreateScript(data);
        Assert.StartsWith("// Generated by OpenCam", script);
        Assert.DoesNotContain("</script>", script);
        Assert.Contains("window.OpenCamPlayerData = ", script);
    }

    [Fact]
    public void MergedClipCreatesOneLogicalChapter()
    {
        var p = Fixture();
        p = p with { SchemaVersion = 3, Clips = [new() { Id = Guid.NewGuid(), Name = "合併章節",
            SourceId = Guid.Empty, InPts = 0, OutPts = 35000000, Parts = p.Clips }] };
        var data = ProjectWebPlayerDocument.CreateData(p);
        Assert.Single(data.Chapters);
        Assert.Equal(3.5, data.Chapters[0].End);
        Assert.Equal(p.Clips[0].Name, data.Chapters[0].Title);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportPublishesThreeFilesAndDoesNotOverwriteAnotherPackage(bool cancel)
    {
        var root = Directory.CreateTempSubdirectory("opencam-web-test-");
        try
        {
            await using var owner = await new JsonProjectStore().CreateAsync(root.FullName, "test");
            var p = Fixture() with { ProjectId = owner.Current.ProjectId };
            var exporter = new ProjectWebPlayerExporter(new VideoFixtureExporter(cancel));
            var existing = Path.Combine(root.FullName, "index.html");
            await File.WriteAllTextAsync(existing, "keep");
            if (cancel)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exporter.ExportAsync(owner, p,
                    root.FullName, Guid.NewGuid(), new Progress<double>(), new CancellationTokenSource().Token));
                Assert.Empty(Directory.GetFiles(root.FullName, "opencam-player.js", SearchOption.AllDirectories));
                Assert.Single(Directory.GetFiles(root.FullName, "index.html", SearchOption.AllDirectories));
                Assert.Empty(Directory.GetFiles(root.FullName, "media.mp4", SearchOption.AllDirectories));
            }
            else
            {
                var result = await exporter.ExportAsync(owner, p, root.FullName, Guid.NewGuid(), new Progress<double>(), default);
                Assert.True(result.Success, result.Error);
                Assert.Equal("index.html", Path.GetFileName(result.FinalPath));
                var folder = Path.GetDirectoryName(result.FinalPath)!;
                Assert.Equal(3, Directory.GetFiles(folder).Length);
                Assert.Equal("verified video", await File.ReadAllTextAsync(Path.Combine(folder, "media.mp4")));
                var script = await File.ReadAllTextAsync(Path.Combine(folder, "opencam-player.js"));
                var json = script[(script.IndexOf(" = ", StringComparison.Ordinal) + 3)..].Trim().TrimEnd(';');
                using var data = JsonDocument.Parse(json);
                Assert.Equal(2, data.RootElement.GetProperty("chapters").GetArrayLength());
                var html = await File.ReadAllTextAsync(result.FinalPath!);
                Assert.Contains("https://github.com/kaoshou/OpenCam", html);
                Assert.Contains("src=\"opencam-player.js\"", html);
                Assert.DoesNotContain("fetch(", html);
                Assert.Contains("&lt;測試&gt;", html);
            }
            Assert.Equal("keep", await File.ReadAllTextAsync(existing));
        }
        finally { Directory.Delete(root.FullName, true); }
    }

    [Fact]
    public async Task CancelAfterVerifiedVideoCleansOnlyOwnedPackageFiles()
    {
        var root = Directory.CreateTempSubdirectory("opencam-web-cancel-");
        try
        {
            await using var owner = await new JsonProjectStore().CreateAsync(root.FullName, "cancel");
            var p = Fixture() with { ProjectId = owner.Current.ProjectId };
            using var cancellation = new CancellationTokenSource();
            var exporter = new ProjectWebPlayerExporter(new VideoFixtureExporter(false, cancellation));
            var original = Path.Combine(root.FullName, "original.mkv");
            await File.WriteAllTextAsync(original, "original recording");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => exporter.ExportAsync(owner, p, root.FullName,
                Guid.NewGuid(), new Progress<double>(), cancellation.Token));
            Assert.Empty(Directory.GetFiles(root.FullName, "*.mp4", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(root.FullName, "index.html", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(root.FullName, "opencam-player.js", SearchOption.AllDirectories));
            Assert.Equal("original recording", await File.ReadAllTextAsync(original));
        }
        finally { Directory.Delete(root.FullName, true); }
    }

    internal sealed class VideoFixtureExporter(bool cancel, CancellationTokenSource? cancelAfterVideo = null) : IRecordingContentExporter
    {
        public async Task<RecordingExportResult> ExportAsync(IProjectHandle owner, RecordingProject snapshot,
            string directory, Guid id, IProgress<double> progress, CancellationToken ct)
        {
            if (cancel) throw new OperationCanceledException(ct);
            var path = Path.Combine(directory, "verified.mp4");
            await File.WriteAllTextAsync(path, "verified video", ct);
            cancelAfterVideo?.Cancel();
            return new(true, path, null);
        }
    }
}

public partial class RecordingEncoderLifecycleTests
{
    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task EditorExportMenuOffersMp4GifAndWebWithInheritedLabels()
    {
        var state = new ScreenRecorder.Infrastructure.IPC.ProjectSnapshot(Guid.NewGuid(), "menu", "/test", 0, 0,
            ProjectMode.Ready, 1, false, false);
        var vm = new ScreenRecorder.UI.Projects.ProjectWorkspaceViewModel(new ScreenRecorder.UI.Projects.ProjectClient(
            (_, _, _) => Task.FromResult(new ScreenRecorder.Infrastructure.IPC.IpcResponse { Success = true,
                DataJson = JsonSerializer.Serialize(new ScreenRecorder.Infrastructure.IPC.ProjectReply(true, null, state)) })));
        vm.ApplyReply(new(true, null, state));
        var window = new ScreenRecorder.UI.Projects.ProjectWorkspaceView { DataContext = vm };
        window.Show();
        try
        {
            var button = window.FindControl<Avalonia.Controls.Button>("ExportButton")!;
            Assert.True(button.IsEnabled);
            var flyout = Assert.IsType<Avalonia.Controls.MenuFlyout>(button.Flyout);
            flyout.ShowAt(button);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var items = flyout.Items.OfType<Avalonia.Controls.MenuItem>().ToArray();
            Assert.Equal(3, items.Length);
            Assert.Equal(vm.Strings["ProjectExportVideo"], items[0].Header);
            Assert.Equal(vm.Strings["ProjectExportGif"], items[1].Header);
            Assert.Equal(vm.Strings["ProjectExportWeb"], items[2].Header);
            flyout.Hide();
        }
        finally { await window.RequestCloseAsync(); }
    }

    [Fact]
    public async Task WebPlayerExportFlowsThroughIpcAndKeepsPausedProjectEditable()
    {
        await using var scope = new RecordingScope();
        await using var coordinator = new ProjectRecordingCoordinator(scope.Recorder, new JsonProjectStore(),
            new ProjectProbeStub(), new WebPlayerExportTests.VideoFixtureExporter(false));
        var dispatcher = new ProjectIpcDispatcher(coordinator);
        var vm = new ScreenRecorder.UI.Projects.ProjectWorkspaceViewModel(new ScreenRecorder.UI.Projects.ProjectClient(
            (command, request, ct) => dispatcher.DispatchAsync(new() { MessageType = command, PayloadJson = JsonSerializer.Serialize(request) })));
        await vm.CreateAsync(scope.Configuration.OutputDirectory, "web IPC");
        await vm.StartAsync(scope.Configuration);
        await vm.PauseAsync();
        await vm.SaveAsync();
        Assert.True(vm.CanExport, vm.Error);
        vm.LoadWebPlayerLanguages = () => Task.FromResult(new ScreenRecorder.Core.Models.WebPlayerLanguageOptions
            { EnabledLanguages = ["en", "ja"], DefaultLanguage = "ja" });
        await vm.ExportWebPlayerAsync(scope.Configuration.OutputDirectory);
        Assert.Null(vm.Error);
        await UntilAsync(() => coordinator.ExportStatus?.State == RecordingExportState.Succeeded);
        var output = coordinator.ExportStatus!.FinalPath!;
        Assert.Equal("index.html", Path.GetFileName(output));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(output)!, "media.mp4")));
        var script = await File.ReadAllTextAsync(Path.Combine(Path.GetDirectoryName(output)!, "opencam-player.js"));
        using var document = JsonDocument.Parse(script[(script.IndexOf(" = ", StringComparison.Ordinal) + 3)..].Trim().TrimEnd(';'));
        Assert.Equal("ja", document.RootElement.GetProperty("uiLanguages").GetProperty("defaultLanguage").GetString());
        Assert.Equal(new[] { "en", "ja" }, document.RootElement.GetProperty("uiLanguages").GetProperty("enabledLanguages").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(ProjectMode.Paused, coordinator.Mode);
        var invalid = await coordinator.ExportAsync(scope.Configuration.OutputDirectory, coordinator.Current!.Revision,
            Guid.NewGuid(), pathIsFile: true, webPlayer: true);
        Assert.False(invalid.Success);
        await vm.FinishAsync();
    }
}
