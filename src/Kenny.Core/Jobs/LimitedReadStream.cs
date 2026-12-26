namespace Kenny.Core.Jobs;

sealed class LimitedReadStream(Stream source, long maximum) : Stream
{
    readonly Stream _source = source;
    long _remaining = maximum;

    public override bool CanRead => _source.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_remaining <= 0)
        {
            var probe = new byte[1];
            if (await _source.ReadAsync(probe, cancellationToken).ConfigureAwait(false) != 0)
                throw new PdfUploadTooLargeException();
            return 0;
        }
        var count = (int)Math.Min(buffer.Length, _remaining);
        var read = await _source.ReadAsync(buffer[..count], cancellationToken).ConfigureAwait(false);
        _remaining -= read;
        return read;
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

sealed class PdfUploadTooLargeException : Exception;
