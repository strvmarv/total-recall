// The export envelope, read one entry at a time (#258). AOT-safe.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace TotalRecall.Cli.Commands.Memory;

/// <summary>
/// Reads <c>{..., entries: [...]}</c> holding only one entry and a buffer in memory. A UTF-8, UTF-16 or
/// UTF-32 byte order mark is honoured (UTF-8 without one), and bytes that do not decode read as U+FFFD.
/// </summary>
internal sealed class EnvelopeReader : IDisposable
{
    private const string MissingEntries = "Export file missing entries array";

    private readonly Encoding _encoding;
    private readonly int _start; // The length of the byte order mark.
    private readonly int _bufferSize;

    private EnvelopeReader(FileStream source, int bufferSize)
    {
        Source = source;
        _bufferSize = Math.Max(bufferSize, 1);
        (_encoding, _start) = Detect(source);
    }

    /// <summary>The file read from: the input, or the temporary copy of one that cannot seek.</summary>
    internal FileStream Source { get; }

    /// <summary>The largest read buffer any enumeration has needed, in bytes.</summary>
    internal int LargestBuffer { get; private set; }

    public static EnvelopeReader Open(string path, int bufferSize = 64 * 1024)
    {
        var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!source.CanSeek)
            {
                using var piped = source;
                source = CopyToTemp(piped);
            }
            return new EnvelopeReader(source, bufferSize);
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    public void Dispose() => Source.Dispose();

    /// <summary>
    /// The elements of <c>entries</c>, each a copy that stays valid. Each call starts from the beginning;
    /// only one enumeration may run at a time. The whole document is checked, so a fault after the array
    /// (or a missing array) throws only once the enumeration gets there.
    /// </summary>
    /// <exception cref="JsonException">The file is not valid JSON.</exception>
    /// <exception cref="InvalidDataException">The root has no <c>entries</c> array, or two.</exception>
    public IEnumerable<JsonElement> ReadEntries()
    {
        Source.Position = _start;
        using var utf8 = Encoding.CreateTranscodingStream(Source, _encoding, new UTF8Encoding(false), leaveOpen: true);
        var cursor = new Cursor(this, utf8, _bufferSize);
        while (cursor.Next(out var entry))
            yield return entry;
    }

    private static (Encoding, int) Detect(Stream source)
    {
        Span<byte> head = stackalloc byte[4];
        var n = source.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        ReadOnlySpan<byte> read = head[..n];
        // UTF-32 LE starts with the UTF-16 LE mark, so it is tested first.
        if (read.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE, 0, 0])) return (new UTF32Encoding(false, false), 4);
        if (read.StartsWith((ReadOnlySpan<byte>)[0, 0, 0xFE, 0xFF])) return (new UTF32Encoding(true, false), 4);
        if (read.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])) return (new UnicodeEncoding(false, false), 2);
        if (read.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])) return (new UnicodeEncoding(true, false), 2);
        if (read.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) return (new UTF8Encoding(false), 3);
        return (new UTF8Encoding(false), 0);
    }

    // The copy holds the person's memories: owner-only, and gone when closed (on Unix, at once).
    private static FileStream CopyToTemp(Stream input)
    {
        var path = Path.Combine(Path.GetTempPath(), $"total-recall-import-{Path.GetRandomFileName()}.tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite };
        if (OperatingSystem.IsWindows()) options.Options = FileOptions.DeleteOnClose;
        else options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        var copy = new FileStream(path, options);
        try
        {
            if (!OperatingSystem.IsWindows()) File.Delete(path);
            input.CopyTo(copy);
            copy.Position = 0;
            return copy;
        }
        catch
        {
            copy.Dispose();
            throw;
        }
    }

    // One pass over the document. A Utf8JsonReader cannot live across a yield, so each step makes one over
    // the unread bytes and commits its position and state only once the step is whole.
    private sealed class Cursor(EnvelopeReader owner, Stream input, int bufferSize)
    {
        private enum Phase { Root, Property, EntriesValue, OtherValue, Skip, Element, End, Done }

        private byte[] _buffer = new byte[bufferSize];
        private int _position;
        private int _length;
        private bool _final;
        private JsonReaderState _state = new(new JsonReaderOptions { MaxDepth = 128 });
        private Phase _phase = Phase.Root;
        private bool _seenEntries;
        private bool _foundArray;
        private int _skipDepth;
        private Phase _afterSkip;

        public bool Next(out JsonElement entry)
        {
            while (_phase != Phase.Done)
            {
                if (Step(out var found))
                {
                    if (found is { } value)
                    {
                        entry = value;
                        return true;
                    }
                }
                else
                {
                    if (_final) throw new JsonException("Unexpected end of the export file.");
                    Fill();
                }
            }
            if (!_foundArray) throw new InvalidDataException(MissingEntries);
            entry = default;
            return false;
        }

        // False: more bytes are needed.
        private bool Step(out JsonElement? entry)
        {
            entry = null;
            var reader = new Utf8JsonReader(_buffer.AsSpan(_position, _length - _position), _final, _state);
            if (_phase == Phase.End)
            {
                // Anything but white space here makes the reader throw.
                reader.Read();
                Commit(ref reader);
                if (!_final) return false;
                _phase = Phase.Done;
                return true;
            }
            if (_phase == Phase.Skip)
            {
                // Token by token, committing what was read, so a skipped value is never held whole.
                while (reader.Read())
                {
                    if (reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray
                        && reader.CurrentDepth == _skipDepth)
                    {
                        _phase = _afterSkip;
                        Commit(ref reader);
                        return true;
                    }
                }
                Commit(ref reader);
                return false;
            }
            if (!reader.Read()) return false;

            switch (_phase)
            {
                case Phase.Root:
                    if (reader.TokenType == JsonTokenType.StartObject)
                    {
                        _phase = Phase.Property;
                    }
                    else
                    {
                        Skip(ref reader, Phase.End);
                    }
                    break;

                case Phase.Property:
                    if (reader.TokenType == JsonTokenType.EndObject)
                    {
                        _phase = Phase.End;
                    }
                    else if (IsEntries(ref reader))
                    {
                        if (_seenEntries) throw new InvalidDataException("Export file has more than one entries property");
                        _seenEntries = true;
                        _phase = Phase.EntriesValue;
                    }
                    else
                    {
                        _phase = Phase.OtherValue;
                    }
                    break;

                case Phase.OtherValue:
                    Skip(ref reader, Phase.Property);
                    break;

                case Phase.EntriesValue:
                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        _foundArray = true;
                        _phase = Phase.Element;
                    }
                    else
                    {
                        Skip(ref reader, Phase.Property);
                    }
                    break;

                case Phase.Element:
                    if (reader.TokenType == JsonTokenType.EndArray)
                    {
                        _phase = Phase.Property;
                        break;
                    }
                    // Skip a copy first: parsing needs the whole value to be in the buffer.
                    var probe = reader;
                    if (!probe.TrySkip()) return false;
                    entry = JsonElement.ParseValue(ref reader);
                    break;
            }
            Commit(ref reader);
            return true;
        }

        // The token just read starts a value to pass over.
        private void Skip(ref Utf8JsonReader reader, Phase after)
        {
            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            {
                _skipDepth = reader.CurrentDepth;
                _afterSkip = after;
                _phase = Phase.Skip;
            }
            else
            {
                _phase = after;
            }
        }

        private static bool IsEntries(ref Utf8JsonReader reader)
        {
            try
            {
                return reader.ValueTextEquals("entries"u8);
            }
            catch (InvalidOperationException ex)
            {
                // A lone surrogate escape in the name cannot be decoded.
                throw new JsonException("Invalid property name in the export file.", ex);
            }
        }

        private void Commit(ref Utf8JsonReader reader)
        {
            _position += (int)reader.BytesConsumed;
            _state = reader.CurrentState;
        }

        // Keeps the unread bytes and fills the rest of the buffer. The buffer doubles when they take more
        // than half of it, so a large value is rescanned a number of times logarithmic in its size.
        private void Fill()
        {
            var unread = _length - _position;
            var target = _buffer;
            if (unread > _buffer.Length / 2 || _buffer.Length < 2)
            {
                if (_buffer.Length == Array.MaxLength)
                    throw new InvalidDataException("Export file has a value too large to read");
                target = new byte[(int)Math.Min(_buffer.Length * 2L, Array.MaxLength)];
            }
            Buffer.BlockCopy(_buffer, _position, target, 0, unread);
            _buffer = target;
            owner.LargestBuffer = Math.Max(owner.LargestBuffer, target.Length);
            _position = 0;
            var free = _buffer.Length - unread;
            var read = input.ReadAtLeast(_buffer.AsSpan(unread), free, throwOnEndOfStream: false);
            _length = unread + read;
            _final = read < free;
        }
    }
}
