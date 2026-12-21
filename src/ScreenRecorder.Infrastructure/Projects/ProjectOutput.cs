// SPDX-License-Identifier: AGPL-3.0-or-later
using ScreenRecorder.Core.Projects;
using ScreenRecorder.Infrastructure.Session;

namespace ScreenRecorder.Infrastructure.Projects;

/// <summary>Number automatic destinations only. Explicit Save As paths must never be substituted.</summary>
public static class ProjectOutput
{
    public static BoundDirectory CreateFolder(BoundDirectory parent, string stem) =>
        WithAvailableName(parent, stem, "", name => parent.OpenChild(name, create: true, exclusive: true));

    public static string Publish(BoundDirectory directory, string temporary, string title, string extension) =>
        WithAvailableName(directory, ProjectNaming.Stem(title, DateTime.Now), extension,
            name => directory.PublishVerified(temporary, name));

    private static T WithAvailableName<T>(BoundDirectory parent, string stem, string extension, Func<string, T> commit)
    {
        for (var number = 1; ; number++)
        {
            var name = number == 1 ? stem + extension : $"{stem}-{number}{extension}";
            // Only the exclusive filesystem operation can claim a name, even if
            // another process is exporting to this same destination concurrently.
            try { return commit(name); }
            catch (IOException) when (number < 999 && Path.Exists(Path.Combine(parent.CurrentPath, name)))
            {
                // Another entry owns this name. Leave it intact and try the next one.
            }
        }
    }
}
