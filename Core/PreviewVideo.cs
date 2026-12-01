using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace CrossCut.Core;

/// <summary>
/// The picture on the stage, decoded by FFmpeg instead of Media Foundation.
/// MediaElement cannot parse every capture: a 90-minute HEVC recording was
/// reported as 4040 s long, so every jump past 67 minutes was clamped and the
/// preview fell silent while the picture sat on one frame; its jumps also cost
/// up to a second and a half, because it decodes from the keyframe forward
/// before anything moves. FFmpeg reads the same file 4–6× realtime here, so the
/// file is decoded into BGRA frames in the background and drawn as they arrive.
/// A jump restarts the pipe at the target and the first frame lands in about a
/// third of a second.
/// </summary>
public sealed class PreviewVideo
{
    private const int MaxWidth = 1280;
    // A frame that has not arrived this long after it was due is not worth
    // waiting for; the next one takes its place.
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;

    private readonly object _gate = new();
    private Process? _pipe;
    private CancellationTokenSource? _cts;
    private Thread? _reader;
    private byte[]? _latest;
    private byte[] _scratch = Array.Empty<byte>();
    private int _latestId;
    private int _shownId;
    private double _latestStamp = double.NaN;

    private WriteableBitmap? _surface;
    private int _width;
    private int _height;

    private string _path = "";
    private double _duration;
    private double _fps = 30;
    private double _rate = 1;
    private double _target;
    private double _frameTime = double.NaN;

    private bool _playing;
    private double _clockBase;
    private long _clockAt;
    private bool _announceOpen;
    private bool _disposed;

    private readonly ManualResetEventSlim _wake = new(true);

    /// <summary>The first frame of a newly opened recording is on screen.</summary>
    public event Action? Opened;

    /// <summary>The decoder ran out: the recording (or the clip) is over.</summary>
    public event Action? Ended;

    /// <summary>The pipe could not run; the message is fit for the status line.</summary>
    public event Action<string>? Failed;

    /// <summary>The bitmap the Image on the stage draws. One per recording.</summary>
    public ImageSource? Surface => _surface;

    public string Path => _path;
    public double Duration => _duration;
    public double Rate => _rate;
    public double Clock => Math.Max(0, _clockBase + (_playing ? (Environment.TickCount64 - _clockAt) / 1000.0 * _rate : 0));

    /// <summary>The source time of the frame on screen, or NaN before the first one.</summary>
    public double FrameTime => _frameTime;

    /// <summary>Source pixels of the frame, for callers that need the aspect.</summary>
    public int FrameWidth => _width;
    public int FrameHeight => _height;

    /// <summary>
    /// Opens a recording at a source time. The frame size follows the recording
    /// down to a width the preview can draw, so a 1440p capture is not copied
    /// frame for frame through the pipe.
    /// </summary>
    public void Open(string path, double duration, int sourceWidth, int sourceHeight, double fps, double at)
    {
        Stop();

        _path = path;
        _duration = Math.Max(0, duration);
        _fps = fps > 0 && fps < 240 ? fps : 30;
        (_width, _height) = FrameSize(sourceWidth, sourceHeight);
        _scratch = new byte[_width * _height * 4];
        _surface = new WriteableBitmap(_width, _height, 96, 96, PixelFormats.Bgra32, null);

        _clockBase = Math.Max(0, at);
        _clockAt = Environment.TickCount64;
        _frameTime = double.NaN;
        lock (_gate)
        {
            _latest = null;
            _latestId = 0;
            _shownId = 0;
            _latestStamp = double.NaN;
        }

        _announceOpen = true;
        Start(_clockBase);
    }

    public void Play()
    {
        if (_pipe is null) return;
        if (_playing) return;
        _playing = true;
        _clockAt = Environment.TickCount64;
        _wake.Set();
    }

    public void Pause()
    {
        if (!_playing) return;
        _clockBase = Clock;
        _playing = false;
        // The reader parks on the frame it has already read, so a resume carries
        // on from the picture that is on screen instead of decoding it again.
        _wake.Reset();
    }

    public void Stop()
    {
        _playing = false;
        _clockBase = 0;
        _clockAt = Environment.TickCount64;
        _frameTime = double.NaN;
        _latestStamp = double.NaN;
        _wake.Set();
        Kill();
    }

    /// <summary>
    /// Moves the picture. A pipe already decoding near the target is left alone,
    /// which is what makes a resume from pause instant.
    /// </summary>
    public void Seek(double seconds)
    {
        var target = Clamp(seconds);
        _clockBase = target;
        _clockAt = Environment.TickCount64;

        if (_pipe is not null && Math.Abs(target - _target) < 0.75) return;
        Start(target);
    }

    /// <summary>Restarts the pipe when the preview rate changes.</summary>
    public void SetRate(double rate)
    {
        var value = rate > 0.05 ? rate : 1;
        if (Math.Abs(value - _rate) < 0.0001) return;

        var wasPlaying = _playing;
        _rate = value;
        if (_pipe is null) return;

        // The clock is kept where the ear is, then the picture catches up.
        var at = Clamp(Clock);
        _clockBase = at;
        _clockAt = Environment.TickCount64;
        Start(at);
        if (!wasPlaying) _playing = false;
    }

    /// <summary>
    /// UI thread: paints the newest frame into the surface. Returns true when the
    /// picture changed, so the caller can hide a placeholder or a status line.
    /// </summary>
    public bool Pump()
    {
        if (_surface is null) return false;

        double stamp;
        lock (_gate)
        {
            if (_latest is null || _latestId == _shownId) return false;
            _shownId = _latestId;
            stamp = _latestStamp;
            Buffer.BlockCopy(_latest, 0, _scratch, 0, _scratch.Length);
        }

        _surface.WritePixels(new Int32Rect(0, 0, _width, _height), _scratch, _width * 4, 0);
        _frameTime = stamp;

        if (_announceOpen)
        {
            _announceOpen = false;
            Opened?.Invoke();
        }

        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _wake.Dispose();
    }

    // ---- the decode pipe ----------------------------------------------------

    private void Start(double from)
    {
        Kill();
        if (!Ffmpeg.Ready || string.IsNullOrEmpty(_path)) return;

        var ct = new CancellationTokenSource();
        _cts = ct;
        _target = Clamp(from);
        _wake.Set();

        var info = new ProcessStartInfo
        {
            FileName = Ffmpeg.Exe,
            Arguments = Arguments(_target),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        Process process;
        try
        {
            process = new Process { StartInfo = info, EnableRaisingEvents = true };
            if (!process.Start())
            {
                Failed?.Invoke("The preview could not be decoded.");
                return;
            }
        }
        catch
        {
            Failed?.Invoke("The preview could not be decoded.");
            return;
        }

        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        _pipe = process;

        var reader = new Thread(() => Read(process, ct))
        {
            IsBackground = true,
            Name = "preview-video",
        };
        _reader = reader;
        reader.Start();
    }

    private string Arguments(double from)
    {
        var seconds = from.ToString("0.###", CultureInfo.InvariantCulture);
        var fps = _fps.ToString("0.####", CultureInfo.InvariantCulture);
        var filter =
            $"scale={_width}:{_height}:force_original_aspect_ratio=decrease," +
            $"pad={_width}:{_height}:(ow-iw)/2:(oh-ih)/2," +
            "format=bgra";

        return
            $"-hide_banner -v error -nostdin -ss {seconds} -i \"{_path}\" " +
            $"-map 0:v:0 -an -vf \"{filter}\" -r {fps} -f rawvideo -pix_fmt bgra -";
    }

    /// <summary>
    /// Reads whole frames off the pipe and keeps the newest one ready. FFmpeg
    /// blocks on the write once a frame is waiting, so the decode follows the
    /// reader instead of racing through the file at four times the speed.
    /// </summary>
    private void Read(Process process, CancellationTokenSource cts)
    {
        var frameBytes = _width * _height * 4;
        var buffer = new byte[frameBytes];
        var stream = process.StandardOutput.BaseStream;
        var index = 0L;
        var baseAt = Environment.TickCount64;

        try
        {
            while (!cts.IsCancellationRequested)
            {
                var read = 0;
                while (read < frameBytes)
                {
                    var count = stream.Read(buffer, read, frameBytes - read);
                    if (count <= 0)
                    {
                        if (!cts.IsCancellationRequested) AtEnd();
                        return;
                    }

                    read += count;
                }

                var stamp = _target + index / _fps;
                index++;
                Store(buffer, stamp);

                if (!_playing)
                {
                    // Held here, one frame ahead of the pause, until Play or a
                    // seek. The event is cleared once taken, so a pipe opened
                    // while the transport is paused shows that frame and stops
                    // instead of running through the whole recording.
                    _wake.Wait(cts.Token);
                    _wake.Reset();
                    baseAt = Environment.TickCount64 - (long)((stamp - _target) * 1000 / _rate);
                    continue;
                }

                var due = baseAt + (long)((stamp - _target) * 1000 / _rate);
                var wait = due - Environment.TickCount64;
                if (wait > 2) Thread.Sleep((int)Math.Min(wait, 200));
            }
        }
        catch (OperationCanceledException)
        {
            // A newer pipe owns the picture; nothing to report.
        }
        catch (ObjectDisposedException)
        {
            // The pipe was closed under the read when the app moved on.
        }
        catch
        {
            // A broken pipe is reported by AtEnd through the caller's status line.
        }
    }

    private void Store(byte[] buffer, double stamp)
    {
        lock (_gate)
        {
            _latest ??= new byte[buffer.Length];
            Buffer.BlockCopy(buffer, 0, _latest, 0, buffer.Length);
            _latestStamp = stamp;
            _latestId++;
        }
    }

    private void AtEnd()
    {
        if (_duration > 0 && Clock >= _duration - 1.5)
        {
            _dispatcher.BeginInvoke(new Action(() => Ended?.Invoke()));
            return;
        }

        // A pipe that stops early is a file FFmpeg cannot read here; the stage
        // keeps the last frame rather than going black.
        _dispatcher.BeginInvoke(new Action(() => Failed?.Invoke("The preview could not be decoded from here.")));
    }

    private void Kill()
    {
        var cts = _cts;
        var process = _pipe;
        _cts = null;
        _pipe = null;

        try
        {
            cts?.Cancel();
        }
        catch
        {
            // Already gone.
        }

        if (process is not null)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch
            {
                // The process ended on its own.
            }

            try
            {
                process.Dispose();
            }
            catch
            {
                // Nothing left to release.
            }
        }

        // The source is cancelled, not disposed: the reader thread may still be
        // touching the token, and a disposed source would throw instead of
        // ending the read.
        _reader = null;
    }

    private double Clamp(double seconds)
    {
        if (double.IsNaN(seconds) || seconds < 0) return 0;
        return _duration > 0 && seconds > _duration ? _duration : seconds;
    }

    /// <summary>The widest frame the stage needs, keeping the source aspect.</summary>
    private static (int Width, int Height) FrameSize(int width, int height)
    {
        if (width <= 0 || height <= 0) return (960, 540);

        var scale = Math.Min(1.0, MaxWidth / (double)width);
        var w = Math.Max(2, (int)Math.Round(width * scale));
        var h = Math.Max(2, (int)Math.Round(height * scale));
        return (w - w % 2, h - h % 2);
    }
}
