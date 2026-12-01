using System.Globalization;

namespace CrossCut.Core;

/// <summary>
/// The SolveigMM style timecode the Electron build shows and accepts:
/// HH:MM:SS:FF, where the last field is frames.
/// </summary>
public static class Timecode
{
    private static int Rate(double fps) => Math.Max(1, (int)Math.Round(fps > 0 ? fps : 25));

    /// <summary>HH:MM:SS:FF, rounding to the nearest frame.</summary>
    public static string Format(double seconds, double fps)
    {
        var rate = Rate(fps);
        var totalFrames = (long)Math.Round(Math.Max(0, seconds) * rate);
        var frames = totalFrames % rate;
        var total = totalFrames / rate;

        return string.Format(
            CultureInfo.InvariantCulture,
            "{0:00}:{1:00}:{2:00}:{3:00}",
            total / 3600, total / 60 % 60, total % 60, frames);
    }

    /// <summary>HH:MM:SS, or M:SS for short spans, without frames.</summary>
    public static string Short(double seconds)
    {
        var whole = (int)Math.Max(0, Math.Floor(seconds));
        return whole >= 3600
            ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", whole / 3600, whole / 60 % 60, whole % 60)
            : string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}", whole / 60, whole % 60);
    }

    /// <summary>HH:MM:SS:FF, HH:MM:SS, MM:SS, plain seconds or a decimal.</summary>
    public static double Parse(string? text, double fps)
    {
        var value = (text ?? "").Trim();
        if (value.Length == 0) return 0;

        var rate = Rate(fps);

        if (!value.Contains(':') &&
            double.TryParse(value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var plain))
        {
            return Math.Max(0, plain);
        }

        var parts = value.Split(':');
        var numbers = new double[parts.Length];
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index].Trim().Replace(',', '.');
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out numbers[index]) || numbers[index] < 0)
            {
                return 0;
            }
        }

        return numbers.Length switch
        {
            >= 4 => numbers[0] * 3600 + numbers[1] * 60 + numbers[2] + numbers[3] / rate,
            3 => numbers[0] * 3600 + numbers[1] * 60 + numbers[2],
            2 => numbers[0] * 60 + numbers[1],
            _ => numbers[0],
        };
    }
}
