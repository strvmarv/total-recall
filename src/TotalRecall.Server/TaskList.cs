// The task list behind task_create, task_update and task_list (#229): one per server process, in
// memory, shared by the main conversation and its subagents. The Claude Code panel shows it.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace TotalRecall.Server;

/// <summary>
/// Holds the tasks and answers every change with the whole list. A refused call throws
/// <see cref="ArgumentException"/> before anything is changed. Safe for concurrent calls.
/// </summary>
public sealed class TaskList
{
    public const int MaxTasks = 50;
    public const int MaxSubjectsPerCall = 20;
    public const int MaxSubjectLength = 200;

    private const string Completed = "completed";
    private static readonly string[] Statuses = { "pending", "in_progress", Completed };

    // Relaxed, so ordinary non-ASCII text is not written as six characters each; the answer is read by
    // a model and by the panel, never placed in HTML.
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly object _gate = new();
    private readonly List<Entry> _tasks = new();
    private int _nextId = 1;

    private sealed record Entry(string Id, string Subject, string Status);

    /// <summary>
    /// Adds pending tasks. A list in which every task is completed is replaced. Only unfinished tasks
    /// count towards <see cref="MaxTasks"/>: the oldest completed ones are dropped to make room.
    /// </summary>
    public string Create(IReadOnlyList<string> subjects)
    {
        if (subjects.Count is 0 or > MaxSubjectsPerCall)
            throw new ArgumentException($"give 1 to {MaxSubjectsPerCall} subjects");
        var cleaned = subjects.Select(Clean).ToArray();

        lock (_gate)
        {
            var isFinished = _tasks.TrueForAll(t => t.Status == Completed);
            var unfinished = _tasks.Count(t => t.Status != Completed);
            if (unfinished + cleaned.Length > MaxTasks)
                throw new ArgumentException($"the list is full: {MaxTasks} unfinished tasks at most");

            if (isFinished) _tasks.Clear();
            while (_tasks.Count + cleaned.Length > MaxTasks)
                _tasks.RemoveAt(_tasks.FindIndex(t => t.Status == Completed));
            foreach (var subject in cleaned)
                _tasks.Add(new Entry((_nextId++).ToString(CultureInfo.InvariantCulture), subject, "pending"));
            return Write();
        }
    }

    public string Update(string? id, string? status, string? subject)
    {
        if (string.IsNullOrEmpty(id)) throw new ArgumentException("id is required");
        if (status is null && subject is null) throw new ArgumentException("nothing to change: give a status or a subject");
        if (status is not null && !Statuses.Contains(status))
            throw new ArgumentException($"status must be one of: {string.Join(", ", Statuses)}");
        var cleaned = subject is null ? null : Clean(subject);

        lock (_gate)
        {
            var at = _tasks.FindIndex(t => t.Id == id);
            if (at < 0) throw new ArgumentException("no task has that id");
            _tasks[at] = _tasks[at] with { Status = status ?? _tasks[at].Status, Subject = cleaned ?? _tasks[at].Subject };
            return Write();
        }
    }

    public string Read()
    {
        lock (_gate) return Write();
    }

    // Zero-width non-joiner and joiner: format characters that Persian spelling and joined emoji need.
    private static bool IsJoiner(Rune rune) => rune.Value is 0x200C or 0x200D;

    /// <summary>
    /// Control and format characters removed (the two joiners kept), whitespace runs made one space, spaces and
    /// joiners trimmed from the ends.
    /// </summary>
    private static string Clean(string subject)
    {
        var text = new StringBuilder(subject.Length);
        var isGapDue = false;
        foreach (var rune in subject.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                isGapDue = text.Length > 0;
                continue;
            }
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format && !IsJoiner(rune))
                continue;
            if (isGapDue) text.Append(' ');
            isGapDue = false;
            text.Append(rune.ToString());
        }

        var cleaned = text.ToString().Trim(' ', '\u200c', '\u200d');
        if (cleaned.Length == 0) throw new ArgumentException("a subject is empty");
        if (cleaned.Length > MaxSubjectLength)
            throw new ArgumentException($"a subject is over {MaxSubjectLength} characters");
        return cleaned;
    }

    private string Write()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("tasks");
            foreach (var task in _tasks)
            {
                writer.WriteStartObject();
                writer.WriteString("id", task.Id);
                writer.WriteString("subject", task.Subject);
                writer.WriteString("status", task.Status);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
