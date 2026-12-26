// src/TotalRecall.Infrastructure/GitSync/ConfigFileWatch.cs
//
// #354: whether config.toml has a new write worth applying. One look per call: a write is taken only when two looks in
// a row see the same content and last-write time, so a half-written file is never applied. A file that cannot be read
// takes nothing: it is never "no file".

namespace TotalRecall.Infrastructure.GitSync;

/// <summary>See the file header. Not thread-safe: one caller looks.</summary>
public sealed class ConfigFileWatch
{
    /// <summary>What one look saw; <see cref="Content"/> null: no file.</summary>
    private sealed record Look(string? Content, DateTime WrittenUtc);

    private readonly string _path;
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
    private Look? _taken;
    private Look? _previous;
    private string? _failure;

    /// <summary>
    /// Seeded with what is on disk now: construct it before the configuration is loaded, so a change made during
    /// startup is still seen.
    /// </summary>
    public ConfigFileWatch(string path)
    {
        _path = path;
        _taken = _previous = Read();
    }

    /// <summary>
    /// True when (content, last-write time) differs from the last one taken and was the same on the previous call.
    /// <paramref name="content"/> null: no file.
    /// </summary>
    public bool TryTake(out string? content)
    {
        content = null;
        var look = Read();
        var stable = look is not null && look == _previous;
        _previous = look;
        if (!stable || look == _taken)
            return false;
        _taken = look;
        content = look!.Content;
        return true;
    }

    /// <summary>
    /// Whether the file still holds what <see cref="TryTake"/> gave. When it does not (or cannot be read), the next
    /// stable look is taken whatever it holds.
    /// </summary>
    internal bool StillHolds(string? content)
    {
        var look = Read();
        if (look is not null && string.Equals(look.Content, content, StringComparison.Ordinal))
            return true;
        _taken = null;
        return false;
    }

    /// <summary>The read error of the looks so far that was not handed out yet, once per distinct failure.</summary>
    internal string? TakeReadFailure()
    {
        var failure = _failure;
        _failure = null;
        return failure;
    }

    private Look? Read()
    {
        try
        {
            // the time first: a write between the two reads differs on the next look
            var written = File.GetLastWriteTimeUtc(_path);
            return new Look(File.ReadAllText(_path), written);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new Look(null, default);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var failure = ex.GetType().Name + ": " + ex.Message;
            if (_reported.Add(failure))
                _failure = failure;
            return null;
        }
    }
}
