using System.Text.Json.Serialization;

namespace CrossCut.Core;

/// <summary>The video stream of a probed file, in the same shape the app used.</summary>
public sealed class VideoStream
{
    public int Index { get; set; }
    public string Codec { get; set; } = "";
    public string CodecLong { get; set; } = "";
    public string Profile { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public string PixFmt { get; set; } = "";
    public double Fps { get; set; }
    public double RFps { get; set; }
    public long Bitrate { get; set; }
    public long Frames { get; set; }
    public string ColorSpace { get; set; } = "";
    public string ColorTransfer { get; set; } = "";
    public string ColorPrimaries { get; set; } = "";
    public string ColorRange { get; set; } = "";
    public string FieldOrder { get; set; } = "";
    public string TimeBase { get; set; } = "";
    public double Duration { get; set; }
    public int Rotation { get; set; }

    /// <summary>10 or 12-bit colour, or an HDR transfer: worth flagging in the UI.</summary>
    [JsonIgnore]
    public bool IsHdr =>
        ColorTransfer.Contains("2084", StringComparison.OrdinalIgnoreCase) ||
        ColorTransfer.Contains("arib-std-b67", StringComparison.OrdinalIgnoreCase) ||
        ColorPrimaries.Contains("2020", StringComparison.OrdinalIgnoreCase);
}

public sealed class AudioStream
{
    public int Index { get; set; }
    public string Codec { get; set; } = "";
    public string CodecLong { get; set; } = "";
    public int SampleRate { get; set; }
    public int Channels { get; set; }
    public string ChannelLayout { get; set; } = "";
    public long Bitrate { get; set; }
    public double Duration { get; set; }
    public string Language { get; set; } = "";
    public int Streams { get; set; }
}

/// <summary>One selectable audio stream, as the track picker lists it.</summary>
public sealed class AudioTrack
{
    public int Index { get; set; }
    public string Codec { get; set; } = "";
    public int Channels { get; set; }
    public string Language { get; set; } = "";
    public string Title { get; set; } = "";
}

public sealed class Chapter
{
    public double Start { get; set; }
    public double End { get; set; }
    public string Title { get; set; } = "";
}

public sealed class MediaInfo
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public string Dir { get; set; } = "";
    public long Size { get; set; }
    public double Duration { get; set; }
    public double StartTime { get; set; }
    public long Bitrate { get; set; }
    public string FormatName { get; set; } = "";
    public string FormatLong { get; set; } = "";
    public VideoStream? Video { get; set; }
    public AudioStream? Audio { get; set; }
    public int SubtitleCount { get; set; }
    public List<Chapter> Chapters { get; set; } = new();
    public int StreamCount { get; set; }
    public List<AudioTrack> AudioTracks { get; set; } = new();
    public bool IsAudioOnly { get; set; }
    public bool IsImage { get; set; }

    /// <summary>A short description for the timeline and lists.</summary>
    [JsonIgnore]
    public string Summary
    {
        get
        {
            if (IsAudioOnly) return $"{Audio?.Codec ?? "audio"} · {Audio?.Channels ?? 0}ch";
            var v = Video;
            if (v is null) return FormatLong;
            return $"{v.Width}×{v.Height} · {(v.RFps > 0 ? v.RFps : v.Fps):0.###} fps · {v.Codec}";
        }
    }
}
