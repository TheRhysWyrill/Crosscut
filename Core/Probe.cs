using System.Globalization;
using System.IO;
using System.Text.Json;

namespace CrossCut.Core;

public static class Probe
{
    /// <summary>Probes one file into the model the whole app shares.</summary>
    public static async Task<MediaInfo> ReadAsync(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("That file is no longer there.", path);
        if (!Ffmpeg.Ready) throw new InvalidOperationException("FFmpeg is not set up yet.");

        var args = $"-v error -print_format json -show_format -show_streams -show_chapters \"{path}\"";
        var (ok, output) = await Ffmpeg.RunCaptureAsync(Ffmpeg.ProbeExe, args, ct);
        if (!ok || output.Trim().Length == 0)
            throw new InvalidDataException("FFprobe could not read this file.");

        var start = output.IndexOf('{');
        if (start < 0) throw new InvalidDataException("FFprobe returned no data for this file.");

        using var doc = JsonDocument.Parse(output[start..]);
        var root = doc.RootElement;

        var info = new MediaInfo
        {
            Path = path,
            Name = Path.GetFileName(path),
            Dir = Path.GetDirectoryName(path) ?? "",
            Size = new FileInfo(path).Length,
        };

        if (root.TryGetProperty("format", out var format))
        {
            info.Duration = Seconds(format, "duration");
            info.Bitrate = Long(format, "bit_rate");
            info.FormatName = String(format, "format_name");
            info.FormatLong = String(format, "format_long_name");
            info.StartTime = Seconds(format, "start_time");
        }

        if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (var stream in streams.EnumerateArray())
            {
                info.StreamCount++;
                var type = String(stream, "codec_type");

                switch (type)
                {
                    case "video":
                        if (info.Video is null)
                        {
                            info.Video = ReadVideo(stream);
                        }
                        break;

                    case "audio":
                        info.AudioTracks.Add(new AudioTrack
                        {
                            Index = (int)Long(stream, "index"),
                            Codec = String(stream, "codec_name"),
                            Channels = (int)Long(stream, "channels"),
                            Language = Tag(stream, "language"),
                            Title = Tag(stream, "title"),
                        });

                        if (info.Audio is null)
                        {
                            info.Audio = new AudioStream
                            {
                                Index = (int)Long(stream, "index"),
                                Codec = String(stream, "codec_name"),
                                CodecLong = String(stream, "codec_long_name"),
                                SampleRate = (int)Long(stream, "sample_rate"),
                                Channels = (int)Long(stream, "channels"),
                                ChannelLayout = String(stream, "channel_layout"),
                                Bitrate = Long(stream, "bit_rate"),
                                Duration = Seconds(stream, "duration"),
                                Language = Tag(stream, "language"),
                                Streams = 0,
                            };
                        }
                        break;

                    case "subtitle":
                        info.SubtitleCount++;
                        break;
                }
            }
        }

        if (info.Audio is not null) info.Audio.Streams = info.AudioTracks.Count;

        if (root.TryGetProperty("chapters", out var chapters) && chapters.ValueKind == JsonValueKind.Array)
        {
            foreach (var chapter in chapters.EnumerateArray())
            {
                info.Chapters.Add(new Chapter
                {
                    Start = Seconds(chapter, "start_time"),
                    End = Seconds(chapter, "end_time"),
                    Title = Tag(chapter, "title"),
                });
            }
        }

        if (info.Duration <= 0 && info.Video is not null) info.Duration = info.Video.Duration;

        info.IsAudioOnly = info.Video is null && info.Audio is not null;
        info.IsImage = info.Video is not null &&
                       info.FormatName.Contains("image", StringComparison.OrdinalIgnoreCase) ||
                       (info.Video is not null && info.Duration <= 0 &&
                        info.FormatName.Contains("_pipe", StringComparison.OrdinalIgnoreCase));

        return info;
    }

    /// <summary>
    /// The video keyframe times of a file, ascending. A lossless cut can only start
    /// on one of these, so the exporter snaps each copied span back to the keyframe
    /// at or before its start.
    /// </summary>
    public static Task<List<double>> KeyframesAsync(string path, CancellationToken ct = default) =>
        ScanKeyframesAsync(path, null, null, ct);

    /// <summary>
    /// The video keyframes inside a stretch of the recording. A window seeks
    /// instead of demuxing the whole file, so it answers in a moment even on a
    /// multi-hour recording; a whole-file scan is minutes of reading and is only
    /// for an explicit request, exactly as `keyframes()` in `server/probe.mjs`
    /// documents.
    /// </summary>
    public static Task<List<double>> KeyframesAsync(string path, double start, double end, CancellationToken ct = default) =>
        ScanKeyframesAsync(path, start, end, ct);

    /// <summary>
    /// The keyframe at or before `time`, looked up inside a short window behind
    /// it. A cut only needs the frame just before it, so this never demuxes the
    /// whole recording: on a multi-hour file a whole-file scan is minutes of
    /// reading, while a few seconds of window answers in under a second. The
    /// window widens when a recording has an unusually long GOP, and `null`
    /// means there is no keyframe to snap to.
    /// </summary>
    public static async Task<double?> KeyframeBeforeAsync(string path, double time, CancellationToken ct = default)
    {
        if (time <= 0.001) return 0;

        foreach (var back in new[] { 12d, 60d, 300d })
        {
            var from = Math.Max(0, time - back);
            var span = time - from + 0.25;
            // `ScanKeyframesAsync` takes a window's start and end. Passing the
            // span here made the window negative, which silently fell back to
            // scanning the whole recording: minutes before every lossless cut.
            var frames = await ScanKeyframesAsync(path, from, from + span, ct);
            if (frames.Count == 0) continue;

            var snap = frames.LastOrDefault(frame => frame <= time + 0.001, double.NaN);
            if (!double.IsNaN(snap)) return snap;
        }

        return null;
    }

    /// <summary>
    /// The first keyframe at or after `time`, looked up inside a short window ahead
    /// of it. A copied span has to begin on a keyframe, so the export encodes the
    /// run-up to the next one instead of dragging in frames from before the cut.
    /// `null` means no keyframe was found in the window.
    /// </summary>
    public static async Task<double?> KeyframeAfterAsync(string path, double time, CancellationToken ct = default)
    {
        if (time <= 0.001) return 0;

        foreach (var ahead in new[] { 15d, 60d, 300d })
        {
            var from = Math.Max(0, time - 0.25);
            var frames = await ScanKeyframesAsync(path, from, from + ahead, ct);
            foreach (var frame in frames)
                if (frame >= time - 0.002) return frame;
        }

        return null;
    }

    private static async Task<List<double>> ScanKeyframesAsync(string path, double? start, double? end, CancellationToken ct)
    {
        var times = new List<double>();
        if (!File.Exists(path) || !Ffmpeg.Ready) return times;

        var length = start.HasValue && end.HasValue ? end.Value - start.Value : 0;
        var windowed = length > 0 && double.IsFinite(length);

        // A caller that asked for a stretch never gets the whole file instead: an
        // inverted window is a bug, not a request to read every frame.
        if (start.HasValue && end.HasValue && !windowed) return times;

        var args = "-v error -select_streams v:0 -skip_frame nokey ";
        if (windowed)
        {
            var from = Math.Max(0, start!.Value).ToString("0.###", CultureInfo.InvariantCulture);
            var span = length.ToString("0.###", CultureInfo.InvariantCulture);
            args += $"-read_intervals {from}%+{span} ";
        }

        args += $"-show_entries frame=pts_time -of csv=p=0 \"{path}\"";

        var (ok, output) = await Ffmpeg.RunCaptureAsync(Ffmpeg.ProbeExe, args, ct);
        if (!ok) return times;

        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim().Trim('"');
            if (line.Length == 0) continue;

            var comma = line.IndexOf(',');
            var value = comma < 0 ? line : line[..comma];
            if (!double.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out var time)) continue;
            if (time >= 0) times.Add(time);
        }

        times.Sort();
        return times;
    }

    private static VideoStream ReadVideo(JsonElement stream)
    {
        var video = new VideoStream
        {
            Index = (int)Long(stream, "index"),
            Codec = String(stream, "codec_name"),
            CodecLong = String(stream, "codec_long_name"),
            Profile = String(stream, "profile"),
            Width = (int)Long(stream, "width"),
            Height = (int)Long(stream, "height"),
            PixFmt = String(stream, "pix_fmt"),
            Fps = Ratio(String(stream, "avg_frame_rate")),
            RFps = Ratio(String(stream, "r_frame_rate")),
            Bitrate = Long(stream, "bit_rate"),
            Frames = Long(stream, "nb_frames"),
            ColorSpace = String(stream, "color_space"),
            ColorTransfer = String(stream, "color_transfer"),
            ColorPrimaries = String(stream, "color_primaries"),
            ColorRange = String(stream, "color_range"),
            FieldOrder = String(stream, "field_order"),
            TimeBase = String(stream, "time_base"),
            Duration = Seconds(stream, "duration"),
        };

        // Phones and some capture tools store rotation rather than turning frames.
        if (stream.TryGetProperty("side_data_list", out var sideData) && sideData.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in sideData.EnumerateArray())
            {
                if (entry.TryGetProperty("rotation", out var rotation) && rotation.TryGetInt32(out var degrees))
                    video.Rotation = degrees;
            }
        }

        var tagRotation = Tag(stream, "rotate");
        if (video.Rotation == 0 && int.TryParse(tagRotation, out var tagDegrees)) video.Rotation = tagDegrees;

        if (video.Fps <= 0) video.Fps = video.RFps;
        return video;
    }

    private static string String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static long Long(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return 0;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt64(out var number) ? number : (long)value.GetDouble(),
            JsonValueKind.String => long.TryParse(value.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0,
            _ => 0,
        };
    }

    private static double Seconds(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return 0;
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.String => double.TryParse(value.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0,
            _ => 0,
        };
    }

    private static string Tag(JsonElement element, string name)
    {
        if (!element.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object) return "";

        foreach (var property in tags.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? "" : property.Value.ToString();
        }

        return "";
    }

    private static double Ratio(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        var slash = value.IndexOf('/');
        if (slash < 0)
            return double.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out var plain) ? plain : 0;

        var top = value[..slash];
        var bottom = value[(slash + 1)..];
        if (!double.TryParse(top, NumberStyles.Any, CultureInfo.InvariantCulture, out var numerator)) return 0;
        if (!double.TryParse(bottom, NumberStyles.Any, CultureInfo.InvariantCulture, out var denominator)) return 0;
        return denominator == 0 ? 0 : numerator / denominator;
    }
}
