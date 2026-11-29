namespace LTEXP.Archive.TapeWriting;

internal sealed class NativeTapeStream : Stream
{
    private readonly NativeArchiveVolume volume;
    private readonly bool write;
    private readonly byte[]? buffer;
    private int buffered;
    private bool closed;
    private bool failedWrite;
    private long position;

    internal NativeTapeStream(NativeArchiveVolume volume, bool write)
    {
        this.volume = volume;
        this.write = write;
        if (write) buffer = new byte[volume.BlockSize * Math.Max(1, (1024 * 1024) / volume.BlockSize)];
    }

    public override bool CanRead => !closed && !write;
    public override bool CanWrite => !closed && write;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => position; set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override int Read(byte[] data, int offset, int count) =>
        ReadAsync(data.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] data, int offset, int count) =>
        WriteAsync(data.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task<int> ReadAsync(byte[] data, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(data.AsMemory(offset, count), cancellationToken).AsTask();
    public override Task WriteAsync(byte[] data, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(data.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(closed, this);
        if (write) throw new NotSupportedException();
        int length = await volume.ReadStreamAsync(destination, cancellationToken).ConfigureAwait(false);
        position = checked(position + length);
        return length;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(closed, this);
        if (!write) throw new NotSupportedException();
        if (failedWrite) throw new IOException("This staging stream has a failed write.");
        try
        {
            while (!source.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int length = Math.Min(buffer!.Length - buffered, source.Length);
                source[..length].CopyTo(buffer.AsMemory(buffered));
                buffered += length;
                position = checked(position + length);
                if (buffered == buffer.Length) await SendBufferAsync(cancellationToken).ConfigureAwait(false);
                source = source[length..];
            }
        }
        catch
        {
            failedWrite = true;
            throw;
        }
    }

    private async ValueTask SendBufferAsync(CancellationToken cancellationToken)
    {
        if (buffered == 0) return;
        try
        {
            await volume.WriteStreamAsync(buffer.AsMemory(0, buffered), cancellationToken).ConfigureAwait(false);
            buffered = 0;
        }
        catch
        {
            failedWrite = true;
            throw;
        }
    }

    public override void Flush() => FlushAsync().GetAwaiter().GetResult();

    public override Task FlushAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(closed, this);
        if (failedWrite) throw new IOException("This staging stream has a failed write.");
        return SendBufferAsync(cancellationToken).AsTask();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) CloseAsync().AsTask().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync() => CloseAsync();

    private async ValueTask CloseAsync()
    {
        if (closed) return;
        closed = true;
        try
        {
            if (write && !failedWrite) await SendBufferAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally { await volume.CloseStreamAsync().ConfigureAwait(false); }
    }
}
