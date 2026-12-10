using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Jellyfin.Plugin.AioStream;

/// <summary>
/// Turns ffmpeg's PGS output (a .sup stream, each segment behind "PG" and its PTS and DTS) into blocks the
/// page reads among the WebVTT it gets for text tracks: per display set (PCS to END) a line
/// "NOTE pgs {seconds} 0", then the set's segments as a Matroska block holds them, in base64. The page
/// decodes and draws the pictures itself.
/// </summary>
internal sealed class SupCues
{
    private const int HeaderLength = 13;

    /// <summary>A display set bigger than this is not a real one: it is dropped.</summary>
    private const int MaxSet = 8 * 1024 * 1024;

    private readonly MemoryStream _set = new();
    private byte[] _buffer = new byte[64 * 1024];
    private int _count;
    private uint _pts;

    /// <summary>Takes what ffmpeg wrote; returns the blocks of the display sets it completed (often none).</summary>
    public ReadOnlyMemory<byte> Push(ReadOnlySpan<byte> data)
    {
        if (_count + data.Length > _buffer.Length)
        {
            Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _count + data.Length));
        }

        data.CopyTo(_buffer.AsSpan(_count));
        _count += data.Length;

        StringBuilder? output = null;
        int pos = 0;
        while (_count - pos >= HeaderLength)
        {
            if (_buffer[pos] != (byte)'P' || _buffer[pos + 1] != (byte)'G')
            {
                pos++; // out of step: find the next segment
                continue;
            }

            uint pts = BinaryPrimitives.ReadUInt32BigEndian(_buffer.AsSpan(pos + 2));
            byte type = _buffer[pos + 10];
            int length = BinaryPrimitives.ReadUInt16BigEndian(_buffer.AsSpan(pos + 11));
            if (_count - pos < HeaderLength + length)
            {
                break;
            }

            if (type == 0x16 || _set.Length == 0)
            {
                // A presentation composition starts a display set, and gives it its time.
                _set.SetLength(0);
                _pts = pts;
            }

            _set.Write(_buffer, pos + 10, 3 + length);
            pos += HeaderLength + length;
            if (type == 0x80)
            {
                output ??= new StringBuilder();
                output.Append("NOTE pgs ")
                    .Append((_pts / 90000.0).ToString("0.###", CultureInfo.InvariantCulture))
                    .Append(" 0\n")
                    .Append(Convert.ToBase64String(_set.GetBuffer(), 0, (int)_set.Length))
                    .Append("\n\n");
                _set.SetLength(0);
            }
            else if (_set.Length > MaxSet)
            {
                _set.SetLength(0);
            }
        }

        _count -= pos;
        Buffer.BlockCopy(_buffer, pos, _buffer, 0, _count);
        return output == null ? ReadOnlyMemory<byte>.Empty : Encoding.ASCII.GetBytes(output.ToString());
    }
}
