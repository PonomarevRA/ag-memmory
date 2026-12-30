namespace AgMemory.Storage.LanceDb;

internal enum KnowledgeDocumentKind { Profile, Task, Annotations, TemporaryNotes }

/// <summary>Describes a rejected replacement using the last committed document size, never the partial output.</summary>
internal sealed class KnowledgeDocumentCapacityException(KnowledgeDocumentKind kind, long usedBytes, long limitBytes)
    : IOException("The proposed knowledge document exceeds its byte quota.")
{
    public KnowledgeDocumentKind Kind { get; } = kind;
    public long UsedBytes { get; } = usedBytes;
    public long LimitBytes { get; } = limitBytes;
}

/// <summary>Stops JSON serialization before a document can exceed its disk budget; the caller owns the inner stream.</summary>
internal sealed class KnowledgeBoundedWriteStream(Stream inner, long maximumBytes,
    KnowledgeDocumentKind? kind = null, long committedBytes = 0) : Stream
{
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

    /// <summary>Rejects an oversized chunk before changing the unpublished file.</summary>
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    /// <summary>Checks the remaining byte budget before passing each JSON chunk to the file.</summary>
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.Length > maximumBytes - inner.Position)
        {
            if (kind is { } resource) throw new KnowledgeDocumentCapacityException(resource, committedBytes, maximumBytes);
            // Legacy file callers rely on the original validation error.
            throw new InvalidDataException("Knowledge document exceeds its size limit.");
        }
        inner.Write(buffer);
    }

    public override void Flush() => inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
