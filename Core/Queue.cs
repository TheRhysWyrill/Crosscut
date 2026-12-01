using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CrossCut.Core;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum JobStatus
{
    Queued,
    Running,
    Done,
    Error,
    Canceled,
    Interrupted,
}

/// <summary>One finished file, as the queue lists it.</summary>
public sealed class JobOutput
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public double Duration { get; set; }
    public SyncReport? Sync { get; set; }
}

/// <summary>What a tool job did: an FFmpeg refresh either installed or found it current.</summary>
public sealed class ToolResult
{
    public bool Updated { get; set; }
    public string Version { get; set; } = "";
}

/// <summary>A unit of work: what to run, where it got to, and what it produced.</summary>
public sealed class QueueJob
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n");
    public string Type { get; set; } = "cut";
    public string Label { get; set; } = "";
    public JobStatus Status { get; set; } = JobStatus.Queued;
    public double Progress { get; set; }
    public string Stage { get; set; } = "";
    /// <summary>How fast the current FFmpeg step is running, such as `4.53x`.</summary>
    public string Speed { get; set; } = "";
    /// <summary>Seconds the current step still needs, from FFmpeg's own rate.</summary>
    public double Eta { get; set; }
    public ExportRequest? Request { get; set; }
    public List<JobOutput> Outputs { get; set; } = new();

    /// <summary>Set for highlight scans: the recording that was read.</summary>
    public string Source { get; set; } = "";
    public bool ForceScan { get; set; }
    /// <summary>Set for vertical shorts: which window and how to lay it out.</summary>
    public ShortRequest? Short { get; set; }
    /// <summary>What a highlight scan found, kept with the job so it survives a quit.</summary>
    public HighlightsResult? Result { get; set; }

    /// <summary>Set for the tools that take their own parameters rather than an export.</summary>
    public AnalyzeRequest? Analyze { get; set; }
    public MuxRequest? Mux { get; set; }
    public ConcatRequest? Concat { get; set; }
    public string VerifyPath { get; set; } = "";

    /// <summary>Set for a full-file waveform overview: the recording, points and track.</summary>
    public string WaveformPath { get; set; } = "";
    public int WaveformBuckets { get; set; } = 4000;
    public int WaveformTrack { get; set; }

    /// <summary>The findings of an analysis or verify run, shown in the panel.</summary>
    public AnalyzeResult? Analysis { get; set; }
    public VerifyResult? Verified { get; set; }
    public ToolResult? Tool { get; set; }
    public string Error { get; set; } = "";
    public List<string> Log { get; set; } = new();
    public long CreatedAt { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long StartedAt { get; set; }
    public long FinishedAt { get; set; }

    [JsonIgnore] public CancellationTokenSource? Cts { get; set; }
    [JsonIgnore] public bool Canceled { get; set; }
}

/// <summary>
/// The export queue: concurrency, pause, cancel, reorder, retry and a job list
/// that survives a quit. Mirrors `server/queue.mjs`.
/// </summary>
public sealed class JobQueue
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private sealed class Stored
    {
        public int Concurrency { get; set; } = 1;
        public List<QueueJob> Jobs { get; set; } = new();
    }

    private static JobQueue? _shared;
    public static JobQueue Shared => _shared ??= new JobQueue();

    private readonly object _sync = new();
    private readonly System.Threading.Timer _saveTimer;
    private bool _dirty;

    public List<QueueJob> Jobs { get; } = new();
    public int Concurrency { get; private set; } = 1;
    public bool Running { get; private set; }
    public int Active { get; private set; }

    /// <summary>Raised after any change; the UI marshals it to the dispatcher.</summary>
    public event Action? Changed;

    private JobQueue()
    {
        _saveTimer = new System.Threading.Timer(_ => Persist(), null, 700, 700);
        Load();
    }

    public Dictionary<string, int> Stats()
    {
        var counts = new Dictionary<string, int>
        {
            ["queued"] = 0, ["running"] = 0, ["done"] = 0, ["error"] = 0, ["canceled"] = 0, ["interrupted"] = 0,
        };

        lock (_sync)
        {
            foreach (var job in Jobs)
            {
                var key = job.Status.ToString().ToLowerInvariant();
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        }

        return counts;
    }

    public QueueJob Add(string label, ExportRequest request)
    {
        var job = new QueueJob
        {
            Label = label.Length > 0 ? label : "cut",
            Request = request,
            Status = JobStatus.Queued,
        };

        lock (_sync) Jobs.Add(job);
        Notify(true);
        if (Running) Pump();
        return job;
    }

    /// <summary>Queues a highlight scan; its findings land on `Result` when it finishes.</summary>
    public QueueJob AddScan(string label, string source, bool force)
    {
        var job = new QueueJob
        {
            Type = "highlights",
            Label = label.Length > 0 ? label : "highlights",
            Source = source,
            ForceScan = force,
            Status = JobStatus.Queued,
        };

        lock (_sync) Jobs.Add(job);
        Notify(true);
        if (Running) Pump();
        return job;
    }

    /// <summary>Queues a silence / black / scene analysis of one recording.</summary>
    public QueueJob AddAnalyze(string label, AnalyzeRequest request)
    {
        var job = new QueueJob
        {
            Type = "analyze",
            Label = label.Length > 0 ? label : $"analyse {request.Kind}",
            Analyze = request,
            Status = JobStatus.Queued,
        };

        lock (_sync) Jobs.Add(job);
        Notify(true);
        if (Running) Pump();
        return job;
    }

    /// <summary>Queues a video + audio merge (the audio-desync repair path).</summary>
    public QueueJob AddMux(string label, MuxRequest request)
    {
        var job = new QueueJob
        {
            Type = "mux",
            Label = label.Length > 0 ? label : "merge audio",
            Mux = request,
            Status = JobStatus.Queued,
        };

        lock (_sync) Jobs.Add(job);
        Notify(true);
        if (Running) Pump();
        return job;
    }

    /// <summary>Queues a join of several files into one.</summary>
    public QueueJob AddConcat(string label, ConcatRequest request)
    {
        var job = new QueueJob
        {
            Type = "concat",
            Label = label.Length > 0 ? label : "join",
            Concat = request,
            Status = JobStatus.Queued,
        };

        lock (_sync) Jobs.Add(job);
        Notify(true);
        if (Running) Pump();
        return job;
    }

    /// <summary>Queues a full decode of a finished file.</summary>
    public QueueJob AddVerify(string label, string path)
    {
        var job = new QueueJob
        {
            Type = "verify",
            Label = label.Length > 0 ? label : "verify",
            VerifyPath = path,
            Status = JobStatus.Queued,
        };

        lock (_sync) Jobs.Add(job);
        Notify(true);
        if (Running) Pump();
        return job;
    }

    /// <summary>Queues the whole-file waveform overview (the timeline's long-view read).</summary>
    public QueueJob AddWaveform(string label, string source, int buckets, int track)
    {
        var job = new QueueJob
        {
            Type = "waveform",
            Label = label.Length > 0 ? label : "waveform",
            WaveformPath = source,
            WaveformBuckets = Math.Clamp(buckets, 1000, 20000),
            WaveformTrack = Math.Max(0, track),
            Status = JobStatus.Queued,
        };

        lock (_sync) Jobs.Add(job);
        Notify(true);
        if (Running) Pump();
        return job;
    }

    /// <summary>Queues an FFmpeg refresh; the download shows up like any other piece of work.</summary>
    public QueueJob AddToolUpdate(string label)
    {
        var job = new QueueJob
        {
            Type = "tool",
            Label = label.Length > 0 ? label : "FFmpeg update",
            Status = JobStatus.Queued,
        };

        lock (_sync) Jobs.Add(job);
        Notify(true);
        if (Running) Pump();
        return job;
    }

    /// <summary>Queues one vertical short, rendered with the same concurrency as an export.</summary>
    public QueueJob AddShort(string label, ShortRequest request)
    {
        var job = new QueueJob
        {
            Type = "short",
            Label = label.Length > 0 ? label : "short",
            Short = request,
            Status = JobStatus.Queued,
        };

        lock (_sync) Jobs.Add(job);
        Notify(true);
        if (Running) Pump();
        return job;
    }

    public void Start()
    {
        lock (_sync) Running = true;
        Notify(true);
        Pump();
    }

    public void Pause()
    {
        lock (_sync) Running = false;
        Notify(true);
    }

    public bool Cancel(string id)
    {
        QueueJob? job;
        lock (_sync) job = Jobs.FirstOrDefault(j => j.Id == id);
        if (job is null) return false;

        job.Canceled = true;
        if (job.Status is JobStatus.Queued or JobStatus.Interrupted)
        {
            job.Status = JobStatus.Canceled;
            job.FinishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Notify(true);
            return true;
        }

        try
        {
            job.Cts?.Cancel();
        }
        catch
        {
            // The process has already gone.
        }

        Notify(true);
        return true;
    }

    public void CancelAll()
    {
        foreach (var job in Snapshot()) Cancel(job.Id);
        lock (_sync) Running = false;
        Notify(true);
    }

    /// <summary>Requeue everything a previous session left half-done.</summary>
    public int ResumeInterrupted()
    {
        var resumed = 0;
        lock (_sync)
        {
            foreach (var job in Jobs.Where(j => j.Status == JobStatus.Interrupted))
            {
                Reset(job);
                job.Status = JobStatus.Queued;
                resumed++;
            }
        }

        if (resumed == 0) return 0;

        Notify(true);
        Start();
        return resumed;
    }

    public bool Retry(string id)
    {
        QueueJob? job;
        lock (_sync) job = Jobs.FirstOrDefault(j => j.Id == id);
        if (job is null || job.Status is JobStatus.Running or JobStatus.Queued) return false;

        lock (_sync)
        {
            Reset(job);
            job.Status = JobStatus.Queued;
        }

        Notify(true);
        if (Running) Pump();
        return true;
    }

    private static void Reset(QueueJob job)
    {
        job.Progress = 0;
        job.Error = "";
        job.Log = new List<string>();
        job.Stage = "";
        job.Speed = "";
        job.Eta = 0;
        job.Canceled = false;
        job.StartedAt = 0;
        job.FinishedAt = 0;
        job.Outputs.Clear();
        job.Result = null;
        job.Analysis = null;
        job.Verified = null;
        job.Tool = null;
    }

    public bool Remove(string id)
    {
        QueueJob? job;
        lock (_sync)
        {
            job = Jobs.FirstOrDefault(j => j.Id == id);
            if (job is null) return false;
            Jobs.Remove(job);
        }

        if (job.Status == JobStatus.Running) job.Cts?.Cancel();
        Notify(true);
        return true;
    }

    public void Clear(IEnumerable<JobStatus>? statuses = null)
    {
        var set = new HashSet<JobStatus>(statuses ?? new[]
        {
            JobStatus.Done, JobStatus.Canceled, JobStatus.Error, JobStatus.Interrupted,
        });

        lock (_sync) Jobs.RemoveAll(j => set.Contains(j.Status));
        Notify(true);
    }

    /// <summary>Reorders the jobs to the given ids; anything unlisted keeps its place at the end.</summary>
    public void Reorder(IReadOnlyList<string> ids)
    {
        lock (_sync)
        {
            var map = Jobs.ToDictionary(j => j.Id);
            var ordered = ids.Select(id => map.GetValueOrDefault(id)).Where(j => j is not null).Cast<QueueJob>().ToList();
            foreach (var job in Jobs)
                if (!ids.Contains(job.Id)) ordered.Add(job);

            Jobs.Clear();
            Jobs.AddRange(ordered);
        }

        Notify(true);
    }

    public int SetConcurrency(int value)
    {
        var next = Math.Clamp(value, 1, 8);
        lock (_sync) Concurrency = next;
        Notify(true);
        if (Running) Pump();
        return next;
    }

    public List<QueueJob> Snapshot()
    {
        lock (_sync) return Jobs.ToList();
    }

    private void Pump()
    {
        List<QueueJob> starting = new();

        lock (_sync)
        {
            if (!Running) return;

            while (Active < Concurrency)
            {
                var next = Jobs.FirstOrDefault(j => j.Status == JobStatus.Queued);
                if (next is null) break;

                next.Status = JobStatus.Running;
                next.StartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                next.Progress = 0;
                next.Error = "";
                next.Stage = "";
                next.Speed = "";
                next.Eta = 0;
                next.Log.Clear();
                next.Cts = new CancellationTokenSource();
                next.Canceled = false;
                Active++;
                starting.Add(next);
            }

            if (Active == 0 && !Jobs.Any(j => j.Status == JobStatus.Queued)) Running = false;
        }

        if (starting.Count == 0)
        {
            Notify();
            return;
        }

        Notify(true);
        foreach (var job in starting) _ = Task.Run(() => ExecuteAsync(job));
    }

    private async Task ExecuteAsync(QueueJob job)
    {
        var request = job.Request;
        var token = job.Cts?.Token ?? CancellationToken.None;

        void Log(string line)
        {
            job.Log.Add(line);
            if (job.Log.Count > 600) job.Log.RemoveAt(0);
        }

        IProgress<(double Fraction, string Detail)> progress = new Progress<(double Fraction, string Detail)>(value =>
        {
            job.Progress = Math.Clamp(value.Fraction * 100, 0, 100);
            job.Stage = value.Detail;
            Notify();
        });

        void Percent(double percent, string detail) => progress.Report((percent / 100, detail));

        // An export reports its step, its speed and its estimate together, so the
        // row can read like the Electron queue's "3.2x · 1m 40s left".
        IProgress<ExportProgress> exportProgress = new Progress<ExportProgress>(value =>
        {
            job.Progress = Math.Clamp(value.Fraction * 100, 0, 100);
            job.Stage = value.Stage;
            job.Speed = value.Speed;
            job.Eta = value.Eta;
            Notify();
        });

        try
        {
            if (job.Type == "highlights")
            {
                job.Result = await Highlights.ScanAsync(
                    job.Source, job.ForceScan, Percent,
                    line =>
                    {
                        Log(line);
                        Notify();
                    },
                    token);

                job.Status = job.Canceled ? JobStatus.Canceled : JobStatus.Done;
                job.Progress = 100;
            }
            else if (job.Type == "analyze" && job.Analyze is not null)
            {
                job.Analysis = await Analyzer.RunAsync(
                    job.Analyze, progress,
                    line =>
                    {
                        Log(line);
                        Notify();
                    },
                    token);

                job.Status = job.Canceled ? JobStatus.Canceled : JobStatus.Done;
                job.Progress = 100;
            }
            else if (job.Type == "verify" && job.VerifyPath.Length > 0)
            {
                job.Verified = await Verifier.RunAsync(
                    new VerifyRequest { Path = job.VerifyPath }, progress,
                    line =>
                    {
                        Log(line);
                        Notify();
                    },
                    token);

                job.Status = job.Canceled ? JobStatus.Canceled : JobStatus.Done;
                job.Progress = 100;
            }
            else if (job.Type == "mux" && job.Mux is not null)
            {
                var merged = await Muxer.RunAsync(
                    job.Mux, progress,
                    line =>
                    {
                        Log(line);
                        Notify();
                    },
                    token);

                if (job.Canceled)
                {
                    job.Status = JobStatus.Canceled;
                }
                else
                {
                    job.Status = JobStatus.Done;
                    job.Progress = 100;
                    job.Outputs = new List<JobOutput>
                    {
                        new() { Path = merged.Path, Size = merged.Size, Duration = merged.Duration, Sync = merged.Sync },
                    };
                }
            }
            else if (job.Type == "concat" && job.Concat is not null)
            {
                var joined = await Concat.RunAsync(
                    job.Concat, progress,
                    line =>
                    {
                        Log(line);
                        Notify();
                    },
                    token);

                if (job.Canceled)
                {
                    job.Status = JobStatus.Canceled;
                }
                else
                {
                    job.Status = JobStatus.Done;
                    job.Progress = 100;
                    job.Outputs = new List<JobOutput>
                    {
                        new()
                        {
                            Path = joined.Output.Path,
                            Size = joined.Output.Size,
                            Duration = joined.Output.Duration,
                            Sync = joined.Output.Sync,
                        },
                    };
                }
            }
            else if (job.Type == "short" && job.Short is not null)
            {
                var results = await Highlights.ExportShortAsync(
                    job.Short, Percent,
                    line =>
                    {
                        Log(line);
                        Notify();
                    },
                    token);

                if (job.Canceled)
                {
                    job.Status = JobStatus.Canceled;
                }
                else
                {
                    job.Status = JobStatus.Done;
                    job.Progress = 100;
                    job.Outputs = results.Select(r => new JobOutput
                    {
                        Path = r.Path,
                        Size = r.Size,
                        Duration = r.Duration,
                        Sync = r.Sync,
                    }).ToList();
                }
            }
            else if (job.Type == "waveform" && job.WaveformPath.Length > 0)
            {
                // The whole file, once, into the timeline cache: a long view then
                // draws it instead of decoding its window again.
                Percent(0, "Reading audio");
                var info = await Probe.ReadAsync(job.WaveformPath, token);
                if (info.Audio is null) throw new InvalidOperationException("This clip has no audio to draw");

                var peaks = await TimelineCache.PeaksAsync(
                    job.WaveformPath, job.WaveformTrack, 0, info.Duration, job.WaveformBuckets, token);
                if (peaks.Length < 2) throw new InvalidOperationException("This clip has no audio to draw");

                Log($"Waveform overview built with {peaks.Length} points");
                job.Status = job.Canceled ? JobStatus.Canceled : JobStatus.Done;
                job.Progress = 100;
                job.Stage = "";
            }
            else if (job.Type == "tool")
            {
                var (updated, version) = await FfmpegUpdate.InstallAsync(
                    new Progress<(double Percent, string Stage)>(value =>
                    {
                        job.Progress = Math.Clamp(value.Percent, 0, 100);
                        job.Stage = value.Stage;
                        Notify();
                    }),
                    line =>
                    {
                        Log(line);
                        Notify();
                    },
                    token);

                job.Tool = new ToolResult { Updated = updated, Version = version };
                job.Status = job.Canceled ? JobStatus.Canceled : JobStatus.Done;
                job.Progress = 100;
                job.Stage = "";
            }
            else if (request is null)
            {
                job.Status = JobStatus.Error;
                job.Error = "That job has no export settings.";
            }
            else
            {
                var results = await Exporter.RunAsync(request, exportProgress, line =>
                {
                    Log(line);
                    Notify();
                }, token);

                if (job.Canceled)
                {
                    job.Status = JobStatus.Canceled;
                }
                else
                {
                    job.Status = JobStatus.Done;
                    job.Progress = 100;
                    job.Outputs = results.Select(r => new JobOutput
                    {
                        Path = r.Path,
                        Size = r.Size,
                        Duration = r.Duration,
                        Sync = r.Sync,
                    }).ToList();
                }
            }
        }
        catch (OperationCanceledException)
        {
            job.Status = JobStatus.Canceled;
        }
        catch (Exception ex)
        {
            job.Status = job.Canceled ? JobStatus.Canceled : JobStatus.Error;
            job.Error = ex.Message;
            Log($"ERROR: {ex.Message}");
        }

        job.FinishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        job.Cts?.Dispose();
        job.Cts = null;

        lock (_sync)
        {
            Active = Math.Max(0, Active - 1);
            if (Active == 0 && !Jobs.Any(j => j.Status == JobStatus.Queued)) Running = false;
        }

        Notify(true);
        Pump();
    }

    private void Notify(bool immediate = false)
    {
        _dirty = true;
        if (immediate) Persist();
        Changed?.Invoke();
    }

    private void Persist()
    {
        if (!_dirty) return;
        _dirty = false;

        try
        {
            Stored stored;
            lock (_sync)
            {
                stored = new Stored
                {
                    Concurrency = Concurrency,
                    Jobs = Jobs
                        .Where(j => j.Status != JobStatus.Done || j.Outputs.Count > 0)
                        .TakeLast(200)
                        .Select(j => new QueueJob
                        {
                            Id = j.Id,
                            Type = j.Type,
                            Label = j.Label,
                            Status = j.Status,
                            Progress = j.Progress,
                            Stage = j.Stage,
                            Speed = j.Speed,
                            Eta = j.Eta,
                            Request = j.Request,
                            Outputs = j.Outputs,
                            Source = j.Source,
                            ForceScan = j.ForceScan,
                            Short = j.Short,
                            Result = j.Result,
                            Analyze = j.Analyze,
                            Mux = j.Mux,
                            Concat = j.Concat,
                            VerifyPath = j.VerifyPath,
                            WaveformPath = j.WaveformPath,
                            WaveformBuckets = j.WaveformBuckets,
                            WaveformTrack = j.WaveformTrack,
                            Analysis = j.Analysis,
                            Verified = j.Verified,
                            Tool = j.Tool,
                            Error = j.Error,
                            Log = j.Log.ToList(),
                            CreatedAt = j.CreatedAt,
                            StartedAt = j.StartedAt,
                            FinishedAt = j.FinishedAt,
                        })
                        .ToList(),
                };
            }

            AppPaths.Ensure(AppPaths.Data);
            File.WriteAllText(AppPaths.QueueFile, JsonSerializer.Serialize(stored, Options));
        }
        catch
        {
            // A read-only profile must not break the queue.
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(AppPaths.QueueFile)) return;

            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(AppPaths.QueueFile), Options);
            if (stored is null) return;

            Concurrency = Math.Clamp(stored.Concurrency, 1, 8);
            foreach (var job in stored.Jobs)
            {
                // A job that was running when the app closed never finished.
                if (job.Status == JobStatus.Running) job.Status = JobStatus.Interrupted;
                Jobs.Add(job);
            }
        }
        catch
        {
            // A damaged queue file must not stop the app.
        }
    }
}
