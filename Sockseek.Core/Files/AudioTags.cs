using System.Runtime.CompilerServices;

namespace Sockseek.Core;

/// <summary>
/// Opens audio files to read their tags and properties. They come from other users, and TagLib reads
/// nested parts recursively without a limit: a small crafted file overflows the stack, which nothing can catch.
/// Every part is read from the stream, so the stream stops it in time and the file counts as damaged.
/// </summary>
internal static class AudioTags
{
    // Matching, naming and sharing need tags and audio properties. Cover art can stay on disk.
    private const TagLib.ReadStyle Style = TagLib.ReadStyle.Average | TagLib.ReadStyle.PictureLazy;

    public static TagLib.File Open(string path)
        => TagLib.File.Create(new Source(path, () => File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read), ownsStream: true), Style);

    public static TagLib.File Open(TagLib.File.IFileAbstraction source) => TagLib.File.Create(source, Style);

    /// <summary>A stream to read tags from, which stays open.</summary>
    public static TagLib.File.IFileAbstraction From(string name, Stream stream) => new Source(name, () => stream, ownsStream: false);

    private sealed class Source(string name, Func<Stream> open, bool ownsStream) : TagLib.File.IFileAbstraction
    {
        public string Name => name;
        public Stream ReadStream => new StackCheckedStream(open(), ownsStream);
        public Stream WriteStream => throw new NotSupportedException();
        public void CloseStream(Stream stream) => stream.Dispose();
    }

    private sealed class StackCheckedStream(Stream stream, bool ownsStream) : Stream
    {
        private Stream Checked => RuntimeHelpers.TryEnsureSufficientExecutionStack() ? stream
            : throw new TagLib.CorruptFileException("The file's parts are nested too deeply.");

        public override bool CanRead => stream.CanRead;
        public override bool CanSeek => stream.CanSeek;
        public override bool CanWrite => false;
        public override long Length => Checked.Length;
        public override long Position { get => stream.Position; set => Checked.Position = value; }
        public override int Read(byte[] buffer, int offset, int count) => Checked.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => Checked.Read(buffer);
        public override long Seek(long offset, SeekOrigin origin) => Checked.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && ownsStream) stream.Dispose();
            base.Dispose(disposing);
        }
    }
}
