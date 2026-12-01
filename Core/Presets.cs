using System.Globalization;

namespace CrossCut.Core;

/// <summary>
/// One entry of the export catalogue, mirroring `server/presets.mjs`. `Family`
/// decides how the encoder arguments are assembled and `QualityKind` decides
/// what the quality control means (CRF, a ProRes profile, a width, or nothing).
/// </summary>
public sealed class Preset
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public string Group { get; init; } = "";
    public string Family { get; init; } = "";
    public string Ext { get; init; } = "";
    public string Note { get; init; } = "";
    public string QualityKind { get; init; } = "none";
    public double DefaultQuality { get; init; } = double.NaN;
    public string DefaultSpeed { get; init; } = "";
    public int DefaultAudioBitrate { get; init; }
    public bool AudioOnly { get; init; }
    public bool PreferHardware { get; init; }
    public string AudioCodec { get; init; } = "";

    public bool HasQuality => QualityKind is "crf" or "prores" or "size";

    /// <summary>The combo boxes list presets by name, never by type name.</summary>
    public override string ToString() => Label.Length > 0 ? Label : Id;
}

/// <summary>The arguments one preset contributes to an FFmpeg command.</summary>
public sealed class PresetArgs
{
    public List<string> V { get; } = new();
    public List<string> A { get; } = new();
    public List<string> Container { get; } = new();
    public List<string> VideoFilter { get; } = new();
    public List<string> Notes { get; } = new();
    public string Ext { get; set; } = "";
    public string Family { get; set; } = "";
    public int GifWidth { get; set; } = 480;
    public int GifFps { get; set; } = 15;
    public Preset Preset { get; set; } = new();
}

/// <summary>Everything the export UI collects, matching `ExportOptions`.</summary>
public sealed class ExportOptions
{
    public double Quality { get; set; } = double.NaN;
    public string Speed { get; set; } = "";
    public int AudioBitrate { get; set; }
    public string Scale { get; set; } = "source";
    public string Fps { get; set; } = "source";
    public string Hardware { get; set; } = "none";
    /// <summary>`auto`, `copy`, `none` or `transcode`, as the preset applies it.</summary>
    public string Audio { get; set; } = "auto";
    public bool Loudnorm { get; set; }
    public int GifFps { get; set; } = 15;

    public ExportOptions Clone() => new()
    {
        Quality = Quality,
        Speed = Speed,
        AudioBitrate = AudioBitrate,
        Scale = Scale,
        Fps = Fps,
        Hardware = Hardware,
        Audio = Audio,
        Loudnorm = Loudnorm,
        GifFps = GifFps,
    };
}

public static class Presets
{
    public static readonly IReadOnlyList<Preset> All = new List<Preset>
    {
        // Video --------------------------------------------------------------
        new() { Id = "h264-mp4", Label = "H.264 · MP4", Group = "Video", Family = "x264", Ext = "mp4", QualityKind = "crf", DefaultQuality = 20, DefaultSpeed = "medium", Note = "Plays everywhere. The safe default for delivery." },
        new() { Id = "h264-mkv", Label = "H.264 · MKV", Group = "Video", Family = "x264", Ext = "mkv", QualityKind = "crf", DefaultQuality = 20, DefaultSpeed = "medium", Note = "Same as MP4, container tolerant of odd streams." },
        new() { Id = "hevc-mp4", Label = "H.265 / HEVC · MP4", Group = "Video", Family = "x265", Ext = "mp4", QualityKind = "crf", DefaultQuality = 24, DefaultSpeed = "medium", Note = "Half the size of H.264, slower to encode." },
        new() { Id = "hevc-mkv", Label = "H.265 / HEVC · MKV", Group = "Video", Family = "x265", Ext = "mkv", QualityKind = "crf", DefaultQuality = 24, DefaultSpeed = "medium" },
        new() { Id = "av1-mp4", Label = "AV1 · MP4", Group = "Video", Family = "av1", Ext = "mp4", QualityKind = "crf", DefaultQuality = 32, DefaultSpeed = "medium", Note = "Best compression. Very slow without hardware AV1." },
        new() { Id = "vp9-webm", Label = "VP9 · WebM", Group = "Video", Family = "vp9", Ext = "webm", QualityKind = "crf", DefaultQuality = 32, DefaultSpeed = "medium" },
        new() { Id = "prores-mov", Label = "ProRes 422 · MOV", Group = "Video", Family = "prores", Ext = "mov", QualityKind = "prores", DefaultQuality = 2, Note = "Editing intermediate, huge files, near-lossless." },
        new() { Id = "prores4444-mov", Label = "ProRes 4444 · MOV", Group = "Video", Family = "prores4444", Ext = "mov", QualityKind = "prores", DefaultQuality = 4 },
        new() { Id = "dnxhr-mov", Label = "DNxHR HQ · MOV", Group = "Video", Family = "dnxhr", Ext = "mov", QualityKind = "none", Note = "Avid intermediate format." },
        new() { Id = "h264-fast", Label = "H.264 · Fast (hardware)", Group = "Video", Family = "x264", Ext = "mp4", QualityKind = "crf", DefaultQuality = 23, DefaultSpeed = "veryfast", PreferHardware = true, Note = "Hardware encoder when available. Fast bulk exports." },
        new() { Id = "gif", Label = "Animated GIF", Group = "Video", Family = "gif", Ext = "gif", QualityKind = "size", DefaultQuality = 480, Note = "Short clips only. Width in pixels." },

        // Remux --------------------------------------------------------------
        new() { Id = "copy-mp4", Label = "Remux · MP4", Group = "Remux", Family = "copy", Ext = "mp4", Note = "No re-encode. Instant. Keeps original quality." },
        new() { Id = "copy-mkv", Label = "Remux · MKV", Group = "Remux", Family = "copy", Ext = "mkv" },
        new() { Id = "copy-mov", Label = "Remux · MOV", Group = "Remux", Family = "copy", Ext = "mov" },
        new() { Id = "copy-ts", Label = "Remux · MPEG-TS", Group = "Remux", Family = "copy", Ext = "ts", Note = "Streaming-friendly, tolerant of huge durations." },

        // Audio --------------------------------------------------------------
        new() { Id = "mp3", Label = "MP3 320", Group = "Audio", Family = "audio", AudioOnly = true, Ext = "mp3", AudioCodec = "mp3", DefaultAudioBitrate = 320 },
        new() { Id = "aac-m4a", Label = "AAC · M4A", Group = "Audio", Family = "audio", AudioOnly = true, Ext = "m4a", AudioCodec = "aac", DefaultAudioBitrate = 256 },
        new() { Id = "wav", Label = "WAV · PCM", Group = "Audio", Family = "audio", AudioOnly = true, Ext = "wav", AudioCodec = "pcm" },
        new() { Id = "flac", Label = "FLAC · lossless", Group = "Audio", Family = "audio", AudioOnly = true, Ext = "flac", AudioCodec = "flac" },
        new() { Id = "opus-ogg", Label = "Opus · OGG", Group = "Audio", Family = "audio", AudioOnly = true, Ext = "ogg", AudioCodec = "opus", DefaultAudioBitrate = 160 },
        new() { Id = "audio-copy", Label = "Extract audio · copy", Group = "Audio", Family = "audio", AudioOnly = true, Ext = "mka", AudioCodec = "copy", Note = "Pulls the audio stream out without re-encoding." },

        // Stills -------------------------------------------------------------
        new() { Id = "jpeg-seq", Label = "JPEG sequence", Group = "Stills", Family = "imageseq", Ext = "jpg", QualityKind = "crf", DefaultQuality = 2, Note = "Writes numbered frames into a folder." },
        new() { Id = "png-seq", Label = "PNG sequence", Group = "Stills", Family = "imageseq", Ext = "png", QualityKind = "none" },

        // Utility ------------------------------------------------------------
        new() { Id = "loudnorm-mp4", Label = "Loudness normalise · MP4", Group = "Utility", Family = "loudnorm", Ext = "mp4", DefaultAudioBitrate = 192, Note = "Copies video, re-encodes audio to -16 LUFS." },
    };

    public static Preset Get(string id) =>
        All.FirstOrDefault(p => p.Id == id) ?? All[0];

    /// <summary>The quality figure a preset starts at, used when the UI switches preset.</summary>
    public static double DefaultQuality(Preset preset) =>
        double.IsNaN(preset.DefaultQuality) ? 20 : preset.DefaultQuality;

    public static ExportOptions DefaultOptions(Preset preset, string hardware = "none") => new()
    {
        Quality = preset.HasQuality ? DefaultQuality(preset) : double.NaN,
        Speed = preset.DefaultSpeed,
        AudioBitrate = preset.DefaultAudioBitrate,
        Scale = "source",
        Fps = "source",
        Hardware = hardware,
    };

    /// <summary>Picks the hardware encoder for a family, or null for software.</summary>
    public static string? ResolveHardware(string family, string mode)
    {
        if (mode.Length == 0 || mode == "none") return null;

        var row = family switch
        {
            "x264" => new[] { "h264_nvenc", "h264_qsv", "h264_amf" },
            "x265" => new[] { "hevc_nvenc", "hevc_qsv", "hevc_amf" },
            "av1" => new[] { "av1_nvenc", "av1_qsv", null },
            _ => null,
        };

        if (row is null) return null;

        if (mode == "auto")
        {
            foreach (var name in row)
                if (name is not null && Ffmpeg.HasEncoder(name)) return name;
            return null;
        }

        var wanted = mode switch
        {
            "nvenc" => row[0],
            "qsv" => row[1],
            "amf" => row[2],
            _ => null,
        };

        return wanted is not null && Ffmpeg.HasEncoder(wanted) ? wanted : null;
    }

    private static string SvtPreset(string speed) => speed switch
    {
        "ultrafast" => "12",
        "veryfast" => "10",
        "fast" => "8",
        "slow" => "4",
        "veryslow" => "2",
        _ => "6",
    };

    private static string Vp9CpuUsed(string speed) => speed switch
    {
        "ultrafast" => "6",
        "veryfast" => "5",
        "fast" => "4",
        "slow" => "1",
        "veryslow" => "0",
        _ => "2",
    };

    private static string Num(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>
    /// Turns a preset plus the chosen options into encoder arguments, exactly as
    /// `buildEncode` does: video, audio, container flags and the video filters.
    /// </summary>
    public static PresetArgs Build(string presetId, ExportOptions? options = null, bool faststart = false)
    {
        var preset = Get(presetId);
        options ??= new ExportOptions();
        var quality = double.IsNaN(options.Quality) ? DefaultQuality(preset) : options.Quality;
        var speed = string.IsNullOrEmpty(options.Speed) ? (preset.DefaultSpeed.Length > 0 ? preset.DefaultSpeed : "medium") : options.Speed;
        var audioBitrate = options.AudioBitrate > 0 ? options.AudioBitrate : (preset.DefaultAudioBitrate > 0 ? preset.DefaultAudioBitrate : 192);
        var built = new PresetArgs { Ext = preset.Ext, Family = preset.Family, Preset = preset };

        var v = built.V;
        var a = built.A;
        var container = built.Container;
        var filters = built.VideoFilter;
        var notes = built.Notes;

        if (preset.AudioOnly)
        {
            a.Add("-vn");
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(options.Scale) && options.Scale != "source")
                filters.Add($"scale=-2:{Math.Max(2, ParseInt(options.Scale))}:flags=lanczos");

            if (!string.IsNullOrWhiteSpace(options.Fps) && options.Fps != "source")
                filters.Add($"fps={Num(ParseDouble(options.Fps))}");
        }

        var family = preset.Family;

        switch (family)
        {
            case "x264":
            case "x265":
            case "av1":
            case "vp9":
            {
                var mode = options.Hardware;
                // A preset that does not ask for hardware leaves `auto` to software.
                var hw = ResolveHardware(family, mode == "auto" && !preset.PreferHardware ? "none" : mode);

                if (family == "x264")
                {
                    switch (hw)
                    {
                        case "h264_nvenc":
                            v.AddRange(new[] { "-c:v", "h264_nvenc", "-preset", "p5", "-rc", "vbr", "-cq", Num(quality), "-b:v", "0" });
                            notes.Add("NVENC H.264");
                            break;
                        case "h264_qsv":
                            v.AddRange(new[] { "-c:v", "h264_qsv", "-global_quality", Num(quality) });
                            notes.Add("QSV H.264");
                            break;
                        case "h264_amf":
                            v.AddRange(new[] { "-c:v", "h264_amf", "-rc", "cqp", "-qp_i", Num(quality), "-qp_p", Num(quality), "-quality", "balanced" });
                            notes.Add("AMF H.264");
                            break;
                        default:
                            v.AddRange(new[] { "-c:v", "libx264", "-preset", speed, "-crf", Num(quality) });
                            break;
                    }
                    v.AddRange(new[] { "-pix_fmt", "yuv420p" });
                }
                else if (family == "x265")
                {
                    switch (hw)
                    {
                        case "hevc_nvenc":
                            v.AddRange(new[] { "-c:v", "hevc_nvenc", "-preset", "p5", "-rc", "vbr", "-cq", Num(quality), "-b:v", "0" });
                            notes.Add("NVENC HEVC");
                            break;
                        case "hevc_qsv":
                            v.AddRange(new[] { "-c:v", "hevc_qsv", "-global_quality", Num(quality) });
                            notes.Add("QSV HEVC");
                            break;
                        case "hevc_amf":
                            v.AddRange(new[] { "-c:v", "hevc_amf", "-rc", "cqp", "-qp_i", Num(quality), "-qp_p", Num(quality), "-quality", "balanced" });
                            notes.Add("AMF HEVC");
                            break;
                        default:
                            v.AddRange(new[] { "-c:v", "libx265", "-preset", speed, "-crf", Num(quality) });
                            break;
                    }
                    v.AddRange(new[] { "-pix_fmt", "yuv420p" });
                    if (preset.Ext == "mp4") container.AddRange(new[] { "-tag:v", "hvc1" });
                }
                else if (family == "av1")
                {
                    if (hw == "av1_nvenc")
                    {
                        v.AddRange(new[] { "-c:v", "av1_nvenc", "-preset", "p5", "-rc", "vbr", "-cq", Num(quality), "-b:v", "0" });
                        notes.Add("NVENC AV1");
                    }
                    else if (hw == "av1_qsv")
                    {
                        v.AddRange(new[] { "-c:v", "av1_qsv", "-global_quality", Num(quality) });
                        notes.Add("QSV AV1");
                    }
                    else if (Ffmpeg.HasEncoder("libsvtav1"))
                    {
                        v.AddRange(new[] { "-c:v", "libsvtav1", "-preset", SvtPreset(speed), "-crf", Num(quality) });
                    }
                    else
                    {
                        v.AddRange(new[] { "-c:v", "libaom-av1", "-crf", Num(quality), "-b:v", "0", "-cpu-used", "6", "-row-mt", "1" });
                    }
                    v.AddRange(new[] { "-pix_fmt", "yuv420p" });
                }
                else
                {
                    v.AddRange(new[]
                    {
                        "-c:v", "libvpx-vp9", "-crf", Num(quality), "-b:v", "0", "-row-mt", "1",
                        "-deadline", "good", "-cpu-used", Vp9CpuUsed(speed), "-pix_fmt", "yuv420p",
                    });
                }
                break;
            }

            case "prores":
            case "prores4444":
            {
                var profile = family == "prores4444" ? 4 : (quality >= 0 && quality <= 5 ? (int)quality : 2);
                v.AddRange(new[] { "-c:v", "prores_ks", "-profile:v", profile.ToString(CultureInfo.InvariantCulture), "-vendor", "apl0" });
                v.AddRange(new[] { "-pix_fmt", family == "prores4444" ? "yuva444p10le" : "yuv422p10le" });
                notes.Add("ProRes 422 HQ");
                break;
            }

            case "dnxhr":
                v.AddRange(new[] { "-c:v", "dnxhd", "-profile:v", "dnxhr_hq", "-pix_fmt", "yuv422p" });
                break;

            case "copy":
            case "loudnorm":
                v.AddRange(new[] { "-c:v", "copy" });
                break;

            case "gif":
                // Handled by the filter graph when the piece is written.
                built.GifWidth = (int)Math.Max(120, quality);
                built.GifFps = options.GifFps > 0 ? options.GifFps : 15;
                break;

            case "imageseq":
                v.AddRange(new[] { "-c:v", preset.Ext == "png" ? "png" : "mjpeg" });
                if (preset.Ext != "png") v.AddRange(new[] { "-q:v", Num(quality) });
                v.AddRange(new[] { "-f", "image2" });
                break;

            case "audio":
                a.Add("-vn");
                break;
        }

        // Audio -----------------------------------------------------------------
        var audioMode = string.IsNullOrEmpty(options.Audio) ? "auto" : options.Audio;

        if (preset.AudioOnly)
        {
            var codec = preset.AudioCodec.Length > 0 ? preset.AudioCodec : "aac";
            switch (codec)
            {
                case "copy": a.AddRange(new[] { "-c:a", "copy" }); break;
                case "pcm": a.AddRange(new[] { "-c:a", "pcm_s16le" }); break;
                case "mp3": a.AddRange(new[] { "-c:a", "libmp3lame", "-b:a", $"{audioBitrate}k" }); break;
                case "flac": a.AddRange(new[] { "-c:a", "flac", "-compression_level", "8" }); break;
                case "opus": a.AddRange(new[] { "-c:a", "libopus", "-b:a", $"{audioBitrate}k" }); break;
                default: a.AddRange(new[] { "-c:a", "aac", "-b:a", $"{audioBitrate}k" }); break;
            }
            if (options.Loudnorm) a.AddRange(new[] { "-af", "loudnorm=I=-16:TP=-1.5:LRA=11" });
        }
        else if (family is "copy" or "loudnorm")
        {
            if (audioMode == "none") a.Add("-an");
            else if (family == "loudnorm") a.AddRange(new[] { "-c:a", "aac", "-b:a", $"{audioBitrate}k", "-af", "loudnorm=I=-16:TP=-1.5:LRA=11" });
            else if (audioMode == "transcode") a.AddRange(new[] { "-c:a", "aac", "-b:a", $"{audioBitrate}k" });
            else a.AddRange(new[] { "-c:a", "copy" });
        }
        else if (family is "gif" or "imageseq")
        {
            a.Add("-an");
        }
        else
        {
            if (audioMode == "none") a.Add("-an");
            else if (audioMode == "copy" && family is not ("prores" or "prores4444")) a.AddRange(new[] { "-c:a", "copy" });
            else if (preset.Ext == "webm") a.AddRange(new[] { "-c:a", "libopus", "-b:a", $"{Math.Min(audioBitrate, 256)}k" });
            else if (family is "prores" or "prores4444" or "dnxhr") a.AddRange(new[] { "-c:a", "pcm_s16le" });
            else
            {
                a.AddRange(new[] { "-c:a", "aac", "-b:a", $"{audioBitrate}k" });
                if (options.Loudnorm) a.AddRange(new[] { "-af", "loudnorm=I=-16:TP=-1.5:LRA=11" });
            }
        }

        if (faststart && (preset.Ext == "mp4" || preset.Ext == "mov"))
            container.AddRange(new[] { "-movflags", "+faststart" });

        if (preset.Ext == "mp4" || preset.Ext == "mov")
            container.AddRange(new[] { "-video_track_timescale", "90000" });

        return built;
    }

    private static int ParseInt(string text) =>
        int.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var value) ? value : 0;

    private static double ParseDouble(string text) =>
        double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var value) ? value : 30;
}
