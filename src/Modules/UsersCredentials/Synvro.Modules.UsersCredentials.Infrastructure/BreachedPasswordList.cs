using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Synvro.Modules.UsersCredentials.Application;

namespace Synvro.Modules.UsersCredentials.Infrastructure;

/// <summary>The operator's breached-password list (<c>Passwords:BreachedListPath</c>). No path, no check (AS-USR-17).</summary>
public sealed record BreachedPasswordOptions(string? Path)
{
    public const string Setting = "Passwords:BreachedListPath";
}

/// <summary>No list is configured: nothing is on it. The operator is warned (<see cref="BreachedPasswordReport"/>).</summary>
public sealed class NoBreachedPasswords : IBreachedPasswords
{
    public Task<bool> ContainsAsync(string password, CancellationToken cancellationToken) => Task.FromResult(false);
}

/// <summary>
/// A file in the Pwned Passwords "ordered by hash" text format: a line is the SHA-1 of a password's UTF-8 bytes as 40 hexadecimal digits, optionally <c>:</c> and a number, and the lines
/// ascend by hash. It is searched in place by bisection, so the full list costs no memory. The file is opened once, at start. A lookup that meets a line that is not of the format, or
/// out of order, or finds the file's size changed, fails rather than answer "not listed". A file too large to read at start is read whole afterwards (<see cref="CheckAllAsync"/>).
/// </summary>
public sealed class BreachedPasswordList : IBreachedPasswords, IDisposable
{
    /// <summary>A file up to this size is read whole at start; of a larger one, lines spread over it.</summary>
    public const long WholeReadLimit = 64L * 1024 * 1024;

    private const int HashBytes = 20;
    private const int HashDigits = HashBytes * 2;

    // 40 digits, ':', a 64-bit number and CR LF.
    private const int MaxLine = HashDigits + 1 + 20 + 2;
    private const int Samples = 1000;

    private readonly SafeFileHandle _file;
    private readonly long _length;

    /// <summary>What the full check found; from then on no lookup answers.</summary>
    private volatile string? _fault;

    private BreachedPasswordList(SafeFileHandle file, long length) => (_file, _length) = (file, length);

    /// <summary>Opens and checks the list. Throws <see cref="InvalidOperationException"/> naming the setting, and quoting nothing from the file, when it cannot be used (AS-USR-31).</summary>
    public static BreachedPasswordList Open(string path, long wholeReadLimit = WholeReadLimit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        SafeFileHandle? file = null;
        try
        {
            file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var list = new BreachedPasswordList(file, RandomAccess.GetLength(file));
            if (list._length == 0)
            {
                throw new BreachedListUnavailableException("the file is empty");
            }

            if (list._length <= wholeReadLimit)
            {
                list.CheckWhole(CancellationToken.None);
            }
            else
            {
                list.CheckSamples();
                list.NeedsFullCheck = true;
            }

            return list;
        }
        catch (Exception failure) when (failure is BreachedListUnavailableException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            file?.Dispose();
            var reason = failure is BreachedListUnavailableException ? failure.Message : "the file cannot be opened or read";
            throw new InvalidOperationException(
                $"Setting '{BreachedPasswordOptions.Setting}' cannot be used: {reason}. It must name a readable file of SHA-1 hashes in ascending order, one per line (the Pwned Passwords 'ordered by hash' format). Remove the setting to run without the breached-password check.");
        }
    }

    public Task<bool> ContainsAsync(string password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(password);
        cancellationToken.ThrowIfCancellationRequested();
#pragma warning disable CA5350 // SHA-1 is the key of the list's format, not a protection of anything: the password is stored with Argon2id.
        var wanted = SHA1.HashData(Encoding.UTF8.GetBytes(password));
#pragma warning restore CA5350
        if (_fault is { } fault)
        {
            throw new BreachedListUnavailableException(fault);
        }

        try
        {
            CheckLength();
            var found = Search(wanted);
            CheckLength();
            return Task.FromResult(found);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            throw new BreachedListUnavailableException("the file cannot be read", failure);
        }
    }

    public void Dispose() => _file.Dispose();

    /// <summary>Whether the start looked at only some lines of the file (AS-USR-53).</summary>
    public bool NeedsFullCheck { get; private set; }

    /// <summary>
    /// Reads every line, on another thread. A fault throws, and from then on every lookup fails: a search of such a file may answer "not listed" for a listed password. Cancelling says
    /// nothing about the file.
    /// </summary>
    public Task CheckAllAsync(CancellationToken cancellationToken) => Task.Run(
        () =>
        {
            try
            {
                CheckLength();
                CheckWhole(cancellationToken);
                CheckLength();
            }
            catch (Exception failure) when (failure is BreachedListUnavailableException or IOException or UnauthorizedAccessException)
            {
                _fault = failure is BreachedListUnavailableException ? failure.Message : "the file cannot be read";
                throw new BreachedListUnavailableException(_fault, failure);
            }
        },
        cancellationToken);

    private void CheckLength()
    {
        if (RandomAccess.GetLength(_file) != _length)
        {
            throw new BreachedListUnavailableException("the file's size changed after the start");
        }
    }

    private bool Search(ReadOnlySpan<byte> wanted)
    {
        // Both ends are always starts of lines; 'below' and 'above' are the entries just outside them, which every line between must lie between.
        long from = 0, to = _length;
        byte[]? below = null, above = null;
        while (from < to)
        {
            var start = LineStart(from + ((to - from) / 2), from);
            var (hash, next) = LineAt(start);
            if ((below is not null && Compare(hash, below) <= 0) || (above is not null && Compare(hash, above) >= 0))
            {
                throw NotInOrder();
            }

            var order = Compare(wanted, hash);
            if (order == 0)
            {
                return true;
            }

            if (order < 0)
            {
                (to, above) = (start, hash);
            }
            else
            {
                (from, below) = (next, hash);
            }
        }

        return false;
    }

    /// <summary>Where the line holding byte <paramref name="position"/> starts, no earlier than <paramref name="floor"/>, itself the start of a line.</summary>
    private long LineStart(long position, long floor)
    {
        var first = Math.Max(floor, position - MaxLine);
        Span<byte> before = stackalloc byte[MaxLine];
        before = before[..(int)(position - first)];
        Read(before, first);
        var end = before.LastIndexOf((byte)'\n');
        if (end >= 0)
        {
            return first + end + 1;
        }

        return first == floor ? floor : throw NotTheFormat();
    }

    private (byte[] Hash, long Next) LineAt(long start)
    {
        Span<byte> buffer = stackalloc byte[MaxLine];
        buffer = buffer[..(int)Math.Min(MaxLine, _length - start)];
        Read(buffer, start);
        var end = buffer.IndexOf((byte)'\n');
        if (end >= 0)
        {
            return (Parse(buffer[..end]), start + end + 1);
        }

        // Only the last line may lack its end.
        return start + buffer.Length == _length ? (Parse(buffer), _length) : throw NotTheFormat();
    }

    private void Read(Span<byte> buffer, long offset)
    {
        while (!buffer.IsEmpty)
        {
            var read = RandomAccess.Read(_file, buffer, offset);
            if (read == 0)
            {
                throw new BreachedListUnavailableException("the file ended before its size at the start");
            }

            buffer = buffer[read..];
            offset += read;
        }
    }

    private static byte[] Parse(ReadOnlySpan<byte> line)
    {
        var hash = new byte[HashBytes];
        Parse(line, hash);
        return hash;
    }

    private static void Parse(ReadOnlySpan<byte> line, Span<byte> hash)
    {
        if (line is [.. var body, (byte)'\r'])
        {
            line = body;
        }

        if (line.Length < HashDigits || (line.Length > HashDigits && !IsCount(line[HashDigits..])))
        {
            throw NotTheFormat();
        }

        for (var i = 0; i < HashBytes; i++)
        {
            hash[i] = (byte)((Digit(line[2 * i]) << 4) | Digit(line[(2 * i) + 1]));
        }
    }

    private static bool IsCount(ReadOnlySpan<byte> rest) => rest.Length > 1 && rest[0] == (byte)':' && rest[1..].IndexOfAnyExceptInRange((byte)'0', (byte)'9') < 0;

    private static int Digit(byte c) => c switch
    {
        >= (byte)'0' and <= (byte)'9' => c - '0',
        >= (byte)'A' and <= (byte)'F' => c - 'A' + 10,
        >= (byte)'a' and <= (byte)'f' => c - 'a' + 10,
        _ => throw NotTheFormat(),
    };

    private static int Compare(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) => a.SequenceCompareTo(b);

    private void CheckWhole(CancellationToken cancellationToken)
    {
        var buffer = new byte[1 << 20];
        // Two hashes, used in turn: nothing is allocated for a line.
        byte[] hash = new byte[HashBytes], previous = new byte[HashBytes];
        var first = true;
        var held = 0;
        long offset = 0;
        while (offset < _length || held > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var take = (int)Math.Min(buffer.Length - held, _length - offset);
            Read(buffer.AsSpan(held, take), offset);
            offset += take;
            held += take;
            var at = 0;
            while (at < held)
            {
                var rest = buffer.AsSpan(at, held - at);
                var end = rest.IndexOf((byte)'\n');
                if (end < 0 && offset < _length)
                {
                    break; // the line goes on in the next part
                }

                var line = end < 0 ? rest : rest[..end];
                if (line.Length >= MaxLine)
                {
                    throw NotTheFormat();
                }

                Parse(line, hash);
                if (!first && Compare(hash, previous) <= 0)
                {
                    throw NotInOrder();
                }

                (hash, previous, first) = (previous, hash, false);
                at += line.Length + (end < 0 ? 0 : 1);
            }

            held -= at;
            if (held >= MaxLine)
            {
                throw NotTheFormat();
            }

            buffer.AsSpan(at, held).CopyTo(buffer);
        }
    }

    private void CheckSamples()
    {
        var starts = new SortedSet<long> { 0, LastLine() };
        var window = new byte[2 * MaxLine];
        for (var i = 1; i <= Samples; i++)
        {
            // The first whole line after a point of the file.
            var point = _length / (Samples + 1) * i;
            var buffer = window.AsSpan(0, (int)Math.Min(window.Length, _length - point));
            Read(buffer, point);
            var end = buffer.IndexOf((byte)'\n');
            if (end < 0 && point + buffer.Length < _length)
            {
                throw NotTheFormat();
            }

            if (end >= 0 && point + end + 1 < _length)
            {
                starts.Add(point + end + 1);
            }
        }

        byte[]? previous = null;
        foreach (var start in starts)
        {
            var hash = LineAt(start).Hash;
            if (previous is not null && Compare(hash, previous) <= 0)
            {
                throw NotInOrder();
            }

            previous = hash;
        }
    }

    private long LastLine()
    {
        // The last byte may be the line's own end, so the search for the end before it stops one short.
        Span<byte> tail = stackalloc byte[MaxLine + 1];
        var first = Math.Max(0, _length - tail.Length);
        tail = tail[..(int)(_length - first)];
        Read(tail, first);
        var end = tail[..^1].LastIndexOf((byte)'\n');
        if (end >= 0)
        {
            return first + end + 1;
        }

        return first == 0 ? 0 : throw NotTheFormat();
    }

    private static BreachedListUnavailableException NotTheFormat() => new("a line is not a SHA-1 hash with an optional count");

    private static BreachedListUnavailableException NotInOrder() => new("the hashes are not in ascending order, or one is there twice");
}
