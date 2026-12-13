using System.Globalization;
using System.Text;
using PayloadPanda.Models;

namespace PayloadPanda.Services;

/// <summary>
/// Tells the raw-socket read loop when an HTTP/1.1 response has fully arrived, so it
/// doesn't depend on the server closing the connection: after the head for responses
/// that never carry a body, at <c>Content-Length</c> bytes, or at the final chunk and its
/// trailers. Only an unframed response body can end successfully on connection close.
/// Fed the whole buffer after every read; it remembers how far it has looked.
/// </summary>
internal sealed class ResponseFramer(bool headRequest)
{
    private enum State { Head, Length, Chunked, UntilClose, InvalidChunk, Complete }

    private State _state = State.Head;
    private int _headStart;
    private int _scanFrom;
    private long _bodyEnd;
    private int _chunkPos;

    public bool AcceptsEndOfStream => _state is State.Complete or State.UntilClose;

    public bool IsComplete(byte[] data, int length)
    {
        if (_state == State.Head)
            ReadHead(data, length);

        switch (_state)
        {
            case State.Length:
                if (length >= _bodyEnd)
                    _state = State.Complete;
                break;
            case State.Chunked:
                ReadChunks(data, length);
                break;
        }

        return _state == State.Complete;
    }

    private void ReadHead(byte[] data, int length)
    {
        while (true)
        {
            var sep = RawSocketService.IndexOfHeaderSeparator(data, Math.Max(_headStart, _scanFrom), length);
            if (sep < 0)
            {
                // The separator may straddle two reads: look again from 3 bytes back.
                _scanFrom = Math.Max(_headStart, length - 3);
                return;
            }

            var probe = new ResponseModel();
            var headers = RawSocketService.ParseHead(Encoding.ASCII.GetString(data, _headStart, sep - _headStart), probe);
            var bodyStart = sep + 4;
            var status = probe.StatusCode;

            // Interim responses (100 Continue, 103 Early Hints): the real one follows.
            if (status is >= 100 and < 200 && status != 101)
            {
                _headStart = _scanFrom = bodyStart;
                continue;
            }

            var expected = ExpectedBodyLength(headRequest, status, headers);
            if (expected.HasValue)
            {
                _state = State.Length;
                _bodyEnd = Math.Min(expected.Value, long.MaxValue - bodyStart) + bodyStart;
            }
            else if (IsChunked(headers))
            {
                _state = State.Chunked;
                _chunkPos = bodyStart;
            }
            else
            {
                _state = State.UntilClose;
            }
            return;
        }
    }

    // The final read can include bytes past the message. Use the same rule to
    // stop reading and to limit the bytes made available to the response viewer.
    internal static long? ExpectedBodyLength(bool head, int status, List<KeyValuePair<string, string>> headers)
    {
        if (head || status is 101 or 204 or 304)
            return 0;
        if (ResponseModel.FindHeader(headers, "Transfer-Encoding") is not null)
            return null;
        return long.TryParse(ResponseModel.FindHeader(headers, "Content-Length"),
            NumberStyles.None, CultureInfo.InvariantCulture, out var length) ? length : null;
    }

    internal static bool IsChunked(List<KeyValuePair<string, string>> headers) =>
        ResponseModel.FindHeader(headers, "Transfer-Encoding")?.Split(',')[^1].Trim()
            .Equals("chunked", StringComparison.OrdinalIgnoreCase) == true;

    private void ReadChunks(byte[] data, int length)
    {
        while (true)
        {
            var lineEnd = RawSocketService.FindCrlf(data, _chunkPos, length);
            if (lineEnd < 0)
                return;

            var sizeToken = Encoding.ASCII.GetString(data, _chunkPos, lineEnd - _chunkPos).Trim();
            var semi = sizeToken.IndexOf(';'); // chunk extensions
            if (semi >= 0) sizeToken = sizeToken[..semi];

            if (!int.TryParse(sizeToken, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var size) || size < 0)
            {
                _state = State.InvalidChunk;
                return;
            }

            if (size == 0)
            {
                // Trailer lines, then an empty line, end the message.
                var pos = lineEnd + 2;
                while (true)
                {
                    var trailerEnd = RawSocketService.FindCrlf(data, pos, length);
                    if (trailerEnd < 0)
                        return;
                    if (trailerEnd == pos)
                    {
                        _state = State.Complete;
                        return;
                    }
                    pos = trailerEnd + 2;
                }
            }

            var next = (long)lineEnd + 2 + size + 2; // the chunk data and its trailing CRLF
            if (next > length)
                return;
            if (data[(int)next - 2] != '\r' || data[(int)next - 1] != '\n')
            {
                _state = State.InvalidChunk;
                return;
            }
            _chunkPos = (int)next;
        }
    }
}
