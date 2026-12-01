using System.IO;
using Microsoft.Win32;

namespace CrossCut.Core;

/// <summary>
/// The native file dialogs, configured the way `main.mjs` configures Electron's:
/// the grouped `MEDIA_FILTERS` list, a media picker that can take several files,
/// and the folder picker the export, project and FFmpeg settings use.
/// </summary>
public static class Pickers
{
    private static readonly string[] Extensions =
    {
        "mp4", "m4v", "mkv", "mov", "avi", "webm", "ts", "m2ts", "mts", "mpg", "mpeg",
        "wmv", "flv", "mxf", "ogv", "3gp", "vob",
        "mp3", "wav", "flac", "aac", "m4a", "ogg", "opus", "wma", "mka",
    };

    private static readonly string[] VideoExtensions =
    {
        "mp4", "m4v", "mkv", "mov", "avi", "webm", "ts", "m2ts", "mpg", "wmv", "flv",
    };

    private static readonly string[] AudioExtensions =
    {
        "mp3", "wav", "flac", "aac", "m4a", "ogg", "opus", "wma", "mka",
    };

    /// <summary>`MEDIA_FILTERS` as Win32 filter pairs: Video and audio, Video, Audio, All.</summary>
    private static string MediaFilter =>
        $"Video and audio|{Pattern(Extensions)}|" +
        $"Video|{Pattern(VideoExtensions)}|" +
        $"Audio|{Pattern(AudioExtensions)}|" +
        "All files|*.*";

    public static OpenFileDialog Media(string title, string initial, bool multiple = true)
    {
        var directory = Directory.Exists(initial)
            ? initial
            : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);

        return new OpenFileDialog
        {
            Title = title,
            Filter = MediaFilter,
            Multiselect = multiple,
            InitialDirectory = directory,
        };
    }

    public static OpenFolderDialog Folder(string title, string initial) => new()
    {
        Title = title,
        InitialDirectory = Directory.Exists(initial) ? initial : "",
    };

    private static string Pattern(IEnumerable<string> extensions) =>
        string.Join(";", extensions.Select(extension => $"*.{extension}"));
}
