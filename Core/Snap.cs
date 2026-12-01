namespace CrossCut.Core;

/// <summary>
/// The timeline's snap rule, ported from the Electron canvas: a dragged time
/// sticks to the playhead, a fragment edge or a video keyframe when one is
/// within a few pixels of the pointer. Keeping the arithmetic here lets the
/// engine and the window share one definition of "snapped".
/// </summary>
public static class Snap
{
    /// <summary>How close, in pixels, a candidate has to be to win.</summary>
    public const double Pixels = 9;

    /// <summary>
    /// <paramref name="time"/> pulled onto the nearest candidate that is inside
    /// <paramref name="minimum"/>..<paramref name="maximum"/> and closer than
    /// <paramref name="tolerance"/>.
    /// </summary>
    public static double Time(
        double time,
        double minimum,
        double maximum,
        double tolerance,
        IEnumerable<double> candidates)
    {
        var value = Math.Clamp(time, minimum, Math.Max(minimum, maximum));
        var best = value;
        var bestDistance = tolerance;

        foreach (var candidate in candidates)
        {
            if (double.IsNaN(candidate) || candidate < minimum || candidate > maximum) continue;

            var distance = Math.Abs(candidate - value);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = candidate;
            }
        }

        return best;
    }

    /// <summary>The entry nearest <paramref name="time"/>, or null when none is close enough.</summary>
    public static double? Nearest(IReadOnlyList<double> times, double time, double tolerance)
    {
        if (times.Count == 0) return null;

        // The lists this sees are sorted keyframe times, so a binary search
        // keeps a long capture's thousands of frames cheap to look through.
        var low = 0;
        var high = times.Count - 1;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (times[middle] < time) low = middle + 1;
            else if (times[middle] > time) high = middle - 1;
            else return times[middle];
        }

        double? best = null;
        var bestDistance = tolerance;

        if (low < times.Count)
        {
            var distance = Math.Abs(times[low] - time);
            if (distance <= bestDistance)
            {
                bestDistance = distance;
                best = times[low];
            }
        }

        if (low > 0)
        {
            var distance = Math.Abs(times[low - 1] - time);
            if (distance <= bestDistance) best = times[low - 1];
        }

        return best;
    }
}
