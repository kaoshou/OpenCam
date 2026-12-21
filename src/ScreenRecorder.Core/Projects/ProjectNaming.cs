// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Text;
using ScreenRecorder.Core.Localization;

namespace ScreenRecorder.Core.Projects;

public static class ProjectNaming
{
    // Only filesystem labels are shortened. The project retains its full title and IDs.
    public static string Stem(string name, DateTime now)
    {
        ProjectValidation.ValidateName(name);
        return IsDefaultTitle(name)
            ? now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture)
            : FileStem(name) + "-" + now.ToString("yyMMdd", CultureInfo.InvariantCulture);
    }

    public static string WebFolder(string name, DateTime now) => "Web-" + Stem(name, now);

    public static string SuggestedStem(string name, DateTime now, Guid? clipId = null)
    {
        var stem = Stem(name, now);
        return clipId is Guid id ? $"{stem}-{id.ToString("N")[..8]}" : stem;
    }

    // Recognize both the recorder's date-only title and titles saved by the UI
    // in any language, even when reopening the project in a different locale.
    private static bool IsDefaultTitle(string name)
    {
        const int length = 19;
        if (name.Length < length || !DateTime.TryParseExact(name[^length..],
            ["yyyy-MM-dd HH.mm.ss", "yyyy-MM-dd HH-mm-ss"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out _)) return false;
        var prefix = name[..^length].TrimEnd();
        return prefix.Length == 0 || prefix == LocalizationService.ZhTwDictionary["ProjectDefaultName"]
            || prefix == LocalizationService.ZhCnDictionary["ProjectDefaultName"]
            || prefix == LocalizationService.EnUsDictionary["ProjectDefaultName"]
            || prefix == LocalizationService.JaJpDictionary["ProjectDefaultName"];
    }

    public static string FileStem(string name)
    {
        ProjectValidation.ValidateName(name);
        var result = new StringBuilder();
        foreach (var rune in name.EnumerateRunes())
        {
            var part = Rune.IsLetterOrDigit(rune) || rune.Value is ' ' or '-' or '_'
                ? rune.ToString() : "-";
            if (part == "-" && (result.Length == 0 || result[^1] == '-')) continue;
            if (result.Length + part.Length > 15) break;
            result.Append(part);
        }
        var value = result.ToString().Trim(' ', '-', '_');
        return value.Length == 0 ? "OpenCam" : value;
    }
}
