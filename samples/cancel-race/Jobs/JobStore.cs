namespace Jobs;

public enum JobState { Running, Completed, Cancelled }

/// <summary>A job's row. Records are immutable, so a read is a copy, and Version says which write it came from.</summary>
public sealed record Job(string Id, JobState State, string? Result, int Version);

/// <summary>
/// Where jobs are kept: a dictionary here, a table in a real service. Each call is atomic on its own; a caller that
/// reads a job, decides, and saves it back is not, unless Save notices the row changed in between.
/// </summary>
public sealed class JobStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Job> _rows = new(StringComparer.Ordinal);

    public Job Start(string id)
    {
        lock (_gate)
        {
            if (_rows.ContainsKey(id)) throw new InvalidOperationException($"job {id} exists");
            return _rows[id] = new Job(id, JobState.Running, null, 1);
        }
    }

    public Job Get(string id)
    {
        lock (_gate) return _rows[id];
    }

    /// <summary>Writes a changed copy of a job back. False when the write was refused.</summary>
    public bool Save(Job changed)
    {
        lock (_gate)
        {
            var stored = _rows[changed.Id];
            _rows[changed.Id] = changed with { Version = stored.Version + 1 };
            return true;
        }
    }
}
