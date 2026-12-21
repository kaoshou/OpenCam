using ScreenRecorder.Core.Projects;

namespace ScreenRecorder.Core.Tests;

public sealed class ProjectNamingTests
{
    [Fact]
    public void RenameCanUndoRedoWithoutChangingIdentityOrSources()
    {
        var project = new RecordingProject { ProjectId = Guid.NewGuid(), Name = "Original" };
        var history = new ProjectEditHistory(project);
        history.RenameProject("教學 / Lesson");
        Assert.Equal("教學 / Lesson", history.Current.Name);
        Assert.Equal(project.ProjectId, history.Current.ProjectId);
        Assert.Equal(project.Sources, history.Current.Sources);
        history.Undo();
        Assert.Equal("Original", history.Current.Name);
        history.Redo();
        Assert.Equal("教學 / Lesson", history.Current.Name);
        Assert.Equal(3, history.Current.Revision);
    }

    [Theory]
    [InlineData("../CON:lesson\\test?", "CON-lesson-test")]
    [InlineData("教學 影片", "教學 影片")]
    [InlineData("...", "OpenCam")]
    public void FileStemNeverUsesPathSyntax(string name, string expected)
    {
        Assert.Equal(expected, ProjectNaming.FileStem(name));
    }

    [Theory]
    [InlineData("錄影專案 2026-12-18 13.58.33", true)]
    [InlineData("Recording project 2026-12-18 13-58-33", true)]
    [InlineData("跨平台課程 / 教材名稱很長且包含符號的示範", false)]
    public void NestedMp4FitsLegacyWindowsProjectAndNewRecordings(string title, bool defaultTitle)
    {
        var now = new DateTime(2026, 12, 22, 0, 17, 14);
        var web = ProjectNaming.WebFolder(title, now);
        var mp4 = ProjectNaming.Stem(title, now) + ".mp4";
        var project = ProjectNaming.Stem(title, now);
        if (defaultTitle)
        {
            Assert.Equal("20261222-0017", project);
            Assert.Equal("Web-20261222-0017", web);
            Assert.Equal("20261222-0017.mp4", mp4);
        }
        else
        {
            Assert.StartsWith("跨平台課程", project);
            Assert.InRange(project.Length, 1, 22);
        }
        const string legacy = "OpenCam-錄影專案 2026-12-18 13-58-33-20261218-135857-8e54b78792f04afa95ecd48de0e0af33";
        const string root = @"C:\Users\Student\Videos\ScreenRecordings\OpenCam Recordings";
        foreach (var parent in new[] { legacy, project })
        {
            var path = string.Join('\\', root, parent, web, mp4);
            Assert.InRange(path.Length, 1, 239);
            Assert.DoesNotContain('/', path);
        }
        Assert.True(project.Length < legacy.Length);
    }

    [Fact]
    public void ClipSuggestionsRetainShortDistinctIdsEvenWithLongTitles()
    {
        var now = new DateTime(2026, 12, 22, 0, 17, 14);
        var title = new string('課', 200);
        var first = ProjectNaming.SuggestedStem(title, now, Guid.NewGuid());
        var second = ProjectNaming.SuggestedStem(title, now, Guid.NewGuid());
        Assert.NotEqual(first, second);
        Assert.StartsWith("課", first);
        Assert.InRange(first.Length, 1, 40);
    }

    [Fact]
    public void InvalidRenameLeavesHistoryUntouched()
    {
        var history = new ProjectEditHistory(new() { ProjectId = Guid.NewGuid(), Name = "Original" });
        Assert.ThrowsAny<Exception>(() => history.RenameProject(" "));
        Assert.Equal("Original", history.Current.Name);
        Assert.False(history.CanUndo);
    }
}
