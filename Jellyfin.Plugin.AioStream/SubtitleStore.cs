using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AioStream;

/// <summary>
/// Text subtitle lines kept on disk once read. Each costs a request to the source, so an episode watched again, by
/// someone else or after a restart shouldn't ask for them all again.
///
/// One small file per subtitle track, in Jellyfin's cache folder. A video is known by its size and the start of its
/// content (which holds the ID its muxer gave it), as its name and address can change.
/// </summary>
public sealed class SubtitleStore
{
    /// <summary>How much of a video's start tells it apart.</summary>
    private const int KeyBytes = 16 * 1024;

    private readonly string _folder;
    private readonly ILogger _log;
    private readonly long _maxBytes;
    private readonly object _gate = new();
    private DateTime _trimmed;

    public SubtitleStore(string folder, ILogger log, long maxBytes = 100L * 1024 * 1024)
    {
        _folder = folder;
        _log = log;
        _maxBytes = maxBytes;
    }

    private sealed record Line(long K, long S, long D, string T);

    /// <summary>What a video is kept under; null when too little of it is known.</summary>
    public static string? KeyOf(long size, byte[] head)
    {
        if (size <= 0 || head.Length < KeyBytes)
        {
            return null;
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> number = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(number, size);
        hash.AppendData(number);
        hash.AppendData(head, 0, KeyBytes);
        return Convert.ToHexString(hash.GetHashAndReset())[..32];
    }

    /// <summary>The lines kept of a track, by their block's place in the video (none when nothing is, or it can't be read).</summary>
    public Dictionary<long, SubLine> Load(string key, ulong track)
    {
        lock (_gate)
        {
            string path = PathOf(key, track);
            try
            {
                if (!File.Exists(path))
                {
                    return [];
                }

                Dictionary<long, SubLine> lines = Read(path);
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);   // the longest unused go first (see Trim)
                return lines;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                _log.LogDebug("AIO Stream: saved subtitles couldn't be read: {Message}", ex.Message);
                return [];
            }
        }
    }

    /// <summary>Adds lines to those kept of a track.</summary>
    public void Save(string key, ulong track, IReadOnlyDictionary<long, SubLine> lines)
    {
        lock (_gate)
        {
            string path = PathOf(key, track), temp = path + ".tmp";
            try
            {
                Dictionary<long, SubLine> all = Load(key, track);
                foreach (var (place, line) in lines)
                {
                    all[place] = line;
                }

                Directory.CreateDirectory(_folder);
                using (var zip = new GZipStream(File.Create(temp), CompressionLevel.Fastest))
                {
                    JsonSerializer.Serialize(zip, all.Select(l => new Line(l.Key, l.Value.StartMs, l.Value.DurationMs, l.Value.Text)));
                }

                File.Move(temp, path, overwrite: true);   // whole or not at all
                if (DateTime.UtcNow - _trimmed > TimeSpan.FromHours(1))
                {
                    Trim();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogDebug("AIO Stream: subtitles couldn't be saved: {Message}", ex.Message);
            }
        }
    }

    /// <summary>Deletes the longest unused files while there's more than the limit.</summary>
    public void Trim()
    {
        lock (_gate)
        {
            _trimmed = DateTime.UtcNow;
            var files = new DirectoryInfo(_folder).GetFiles("*.json.gz").OrderBy(f => f.LastWriteTimeUtc).ToList();
            long total = files.Sum(f => f.Length);
            foreach (FileInfo file in files.TakeWhile(_ => total > _maxBytes))
            {
                total -= file.Length;
                file.Delete();
            }
        }
    }

    private static Dictionary<long, SubLine> Read(string path)
    {
        using var zip = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
        var lines = new Dictionary<long, SubLine>();
        foreach (Line line in JsonSerializer.Deserialize<List<Line>>(zip) ?? [])
        {
            lines[line.K] = new SubLine(line.S, line.D, line.T);
        }

        return lines;
    }

    private string PathOf(string key, ulong track) => Path.Combine(_folder, FormattableString.Invariant($"{key}-{track}.json.gz"));
}
