using System.Text;

namespace Avenvail.Api.Files;

/// <summary>How stored text is decoded, by its detected type.</summary>
public static class TextEncodings
{
    private static readonly Encoding Utf8OrLatin1 = Encoding.GetEncoding("utf-8", EncoderFallback.ReplacementFallback, new Latin1Fallback());

    /// <summary>
    /// UTF-8, except that in emails a byte that isn't valid UTF-8 is read as Latin-1: their type doesn't say which of the
    /// two they're in, and one message can mix parts in both.
    /// </summary>
    public static Encoding For(string mimeType) => mimeType == ContentTypes.Email ? Utf8OrLatin1 : Encoding.UTF8;

    private sealed class Latin1Fallback : DecoderFallback
    {
        public override int MaxCharCount => 4;

        public override DecoderFallbackBuffer CreateFallbackBuffer() => new Buffer();

        private sealed class Buffer : DecoderFallbackBuffer
        {
            private byte[] _bytes = [];
            private int _next;

            public override int Remaining => _bytes.Length - _next;

            public override bool Fallback(byte[] bytesUnknown, int index)
            {
                _bytes = [.. bytesUnknown];
                _next = 0;
                return _bytes.Length > 0;
            }

            public override char GetNextChar() => _next < _bytes.Length ? (char)_bytes[_next++] : '\0';

            public override bool MovePrevious()
            {
                if (_next == 0)
                {
                    return false;
                }
                _next--;
                return true;
            }

            public override void Reset()
            {
                _bytes = [];
                _next = 0;
            }
        }
    }
}
