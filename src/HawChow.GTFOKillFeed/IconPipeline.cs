using System;
using System.Collections.Generic;
using System.Threading;

namespace HawChow.GTFOKillFeed;

// Injectable file access. Both members run on the worker, never on the Unity main thread, because a
// dropped UNC share or a slow disk can block for seconds.
internal interface IIconIo
{
    bool TryProbe(string path, out DateTime writeUtc, out long length, out string error);
    byte[] TryRead(string path, long maximumBytes, out string error);
}

// Injectable texture owner. Called on the main thread only: Unity textures cannot be created or
// destroyed anywhere else.
internal interface IIconSink
{
    object Create(byte[] bytes);
    void Release(object texture);
}

internal interface IIconJobRunner
{
    void Run(Action job);
}

internal sealed class ThreadPoolIconJobRunner : IIconJobRunner
{
    internal static readonly ThreadPoolIconJobRunner Instance = new();

    public void Run(Action job)
    {
        if (job == null) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { job(); }
            catch { }
        });
    }
}

// End-to-end icon slot coordinator: "should I look at the file, should I read it, is the result
// still current, what happens to the previous texture". It owns no engine types, so tests drive
// exactly this production path through fake IO/sink/runner objects.
internal sealed class IconPipeline
{
    internal const long MaxIconBytes = 8L * 1024 * 1024;
    private const int MaxResultsPerTick = 4;

    private sealed class Slot
    {
        internal readonly AssetReloadState State = new();
        internal object Texture;
        internal string LoadedPath;
        internal string ContentHash;
        internal float NextProbeAt;
        internal bool Warned;
    }

    private sealed class Job
    {
        internal string Key;
        internal string Path;
        internal bool ReadPhase;
        internal DateTime WriteUtc;
        internal long Length;
        internal bool Ok;
        internal byte[] Bytes;
        internal string ContentHash;
        internal string Error;
        internal Slot Owner;
    }

    private readonly IIconIo _io;
    private readonly IIconSink _sink;
    private readonly IIconJobRunner _runner;
    private readonly Action<string> _warn;
    private readonly Dictionary<string, Slot> _slots = new();
    // One worker at a time. The main thread owns the busy flag until it consumes the result.
    private volatile Job _done;
    private bool _inFlight;

    internal IconPipeline(IIconIo io, IIconSink sink, IIconJobRunner runner, Action<string> warn)
    {
        _io = io;
        _sink = sink;
        _runner = runner ?? ThreadPoolIconJobRunner.Instance;
        _warn = warn;
    }

    internal object Texture(string key)
        => key != null && _slots.TryGetValue(key, out var slot) ? slot.Texture : null;

    internal string LoadedPath(string key)
        => key != null && _slots.TryGetValue(key, out var slot) ? slot.LoadedPath : null;

    internal bool TrackContentHash { get; set; }
    internal string LoadedHash(string key)
        => key != null && _slots.TryGetValue(key, out var slot) ? slot.ContentHash : null;

    internal int FailureCount(string key)
        => key != null && _slots.TryGetValue(key, out var slot) ? slot.State.Failures : 0;

    // Main thread. Never blocks: work is handed to the injected runner and applied on later ticks.
    internal void Tick(string key, string path, float now)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        _slots.TryGetValue(key, out var slot);
        // A new slot is also the request identity. Even A -> B -> A cannot revive the first A.
        if (slot != null && slot.State.Path != path)
        {
            _slots.Remove(key);
            Release(slot.Texture);
            slot = null;
        }
        if (_done != null)
        {
            long timing=HudStageTiming.Begin();
            try { DrainResults(now); }
            finally { HudStageTiming.End(timing,"IconPipeline.DrainResults (inclusive)"); }
        }
        if (_inFlight) return;
        if (string.IsNullOrWhiteSpace(path)) return;
        if (slot == null)
        {
            _slots[key] = slot = new Slot();
            slot.State.Path = path;
        }
        if (!HotReloadPolicy.ShouldProbe(now, slot.NextProbeAt)) return;
        if (TeammateMarkPolicy.IsNetworkPath(path))
        {
            // A UNC/network icon would block the probe itself; refuse it explicitly and keep the
            // bundled/built-in art instead of hanging the HUD.
            WarnOnce(slot, "network icon path refused: " + HotReloadPolicy.SafeFileName(path));
            slot.NextProbeAt = now + AssetReloadState.FailureRetryCeiling;
            return;
        }
        slot.NextProbeAt = now + ProbeInterval(slot.State);
        Start(new Job { Key = key, Path = path, Owner = slot });
    }

    private static float ProbeInterval(AssetReloadState state)
    {
        float backoff = state.Failures <= 0 ? 0f : AssetReloadState.RetryDelay(state.Failures);
        return backoff > HotReloadPolicy.FileProbeSeconds ? backoff : HotReloadPolicy.FileProbeSeconds;
    }

    private void Start(Job job)
    {
        _inFlight = true;
        _runner.Run(() =>
        {
            try
            {
                if (job.ReadPhase)
                {
                    job.Bytes = _io.TryRead(job.Path, MaxIconBytes, out job.Error);
                    job.Ok = job.Bytes != null && job.Bytes.Length > 0;
                    if (job.Ok && TrackContentHash)
                        job.ContentHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(job.Bytes));
                }
                else job.Ok = _io.TryProbe(job.Path, out job.WriteUtc, out job.Length, out job.Error);
            }
            catch (Exception error) { job.Ok = false; job.Error = error.GetType().Name; }
            _done = job;
        });
    }

    private void DrainResults(float now)
    {
        for (int i = 0; i < MaxResultsPerTick; i++)
        {
            Job job = _done;
            if (job == null) return;
            _done = null;
            _inFlight = false;
            if (!_slots.TryGetValue(job.Key, out var slot) || slot != job.Owner) continue;
            if (job.ReadPhase) ApplyRead(slot, job, now);
            else if (!job.Ok) MarkFailure(slot, now, string.IsNullOrEmpty(job.Error) ? "probe failed" : job.Error);
            else if (slot.State.Evaluate(job.Path, job.WriteUtc, job.Length, now) == AssetReloadAction.Reload)
            {
                slot.State.MarkAttempt(now);
                job.ReadPhase = true;
                Start(job);
            }
        }
    }

    private void ApplyRead(Slot slot, Job job, float now)
    {
        if (!job.Ok)
        {
            MarkFailure(slot, now, string.IsNullOrEmpty(job.Error) ? "read failed" : job.Error);
            return;
        }
        object texture = null;
        long timing=HudStageTiming.Begin();
        try { texture = _sink.Create(job.Bytes); }
        catch (Exception error) { MarkFailure(slot, now, "decode threw " + error.GetType().Name); return; }
        finally { HudStageTiming.End(timing,"IconPipeline.texture create/decode/upload"); }
        if (texture == null)
        {
            MarkFailure(slot, now, "not a decodable PNG");
            return;
        }
        object previous = slot.Texture;
        slot.Texture = texture;
        slot.LoadedPath = job.Path;
        slot.ContentHash = job.ContentHash;
        slot.State.MarkLoaded(job.Path, job.WriteUtc, job.Length, now);
        Release(previous);
        slot.Warned = false;
    }

    private void Release(object texture)
    {
        if (texture != null) try { _sink.Release(texture); } catch { }
    }

    private void MarkFailure(Slot slot, float now, string reason)
    {
        slot.State.MarkFailed(now);
        slot.NextProbeAt = now + ProbeInterval(slot.State);
        WarnOnce(slot, "icon reload failed: " + reason);
    }

    private void WarnOnce(Slot slot, string message)
    {
        if (slot.Warned) return;
        slot.Warned = true;
        try { _warn?.Invoke(message); } catch { }
    }
}
