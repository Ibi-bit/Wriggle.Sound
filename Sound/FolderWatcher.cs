using System.Collections.Concurrent;

namespace Wriggle.Sound;

/// <summary>Loads every sound in a folder, and any that appear later, on a background thread.</summary>
public sealed class FolderWatcher : IDisposable
{
    private readonly ConcurrentQueue<(string Path, SoundClip Clip)> _loaded = new();
    private readonly CancellationTokenSource _cancel = new();
    private readonly Task _task;

    public string Folder { get; }

    public FolderWatcher(string folder, ISoundSolver solver)
    {
        Folder = folder;
        _task = Task.Run(() => Watch(solver, _cancel.Token));
    }

    public bool TryTake(out (string Path, SoundClip Clip) item) => _loaded.TryDequeue(out item);

    private async Task Watch(ISoundSolver solver, CancellationToken token)
    {
        var previous = new Dictionary<string, (long, DateTime)>();
        var handled = new Dictionary<string, (long, DateTime)>();
        while (!token.IsCancellationRequested)
        {
            var current = new Dictionary<string, (long, DateTime)>();
            try
            {
                if (Directory.Exists(Folder))
                    foreach (var file in new DirectoryInfo(Folder).GetFiles())
                        if (SoundClip.IsSupported(file.FullName) && file.Length > 0)
                            current[file.FullName] = (file.Length, file.LastWriteTimeUtc);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

            foreach (var (path, stamp) in current.OrderBy(f => f.Key))
            {
                if (token.IsCancellationRequested) return;
                // Wait until the file looks the same two polls running, so half-finished downloads are skipped.
                if (!previous.TryGetValue(path, out var before) || before != stamp) continue;
                if (handled.TryGetValue(path, out var done) && done == stamp) continue;
                handled[path] = stamp;
                try { _loaded.Enqueue((path, SoundClip.Load(path, solver))); }
                catch (Exception ex) { Console.Error.WriteLine($"Skipped {path}: {ex.Message}"); }
            }
            previous = current;
            try { await Task.Delay(1000, token); }
            catch (OperationCanceledException) { return; }
        }
    }

    public void Dispose()
    {
        _cancel.Cancel();
        try { _task.Wait(); } catch (AggregateException) { }
        _cancel.Dispose();
    }
}
