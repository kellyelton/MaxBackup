using System.Buffers;

namespace MaxBackup.ServiceApp;

internal static class SmbFileCopy
{
    public static long Copy(string source, string destination, ISmbSession session, CancellationToken stoppingToken)
    {
        // Open and read the source under the ordinary backup identity, even when it
        // is on the same server as the destination.
        var sourceInfo = new FileInfo(source);
        using var input = File.OpenRead(source);
        var length = input.Length;
        var createdAt = sourceInfo.CreationTimeUtc;
        var modifiedAt = sourceInfo.LastWriteTimeUtc;
        var attributes = sourceInfo.Attributes &
            (FileAttributes.Archive | FileAttributes.Hidden | FileAttributes.ReadOnly | FileAttributes.System);

        var parent = Path.GetDirectoryName(destination)!;
        var temporaryPath = Path.Combine(parent, $".maxbackup-copy-{Guid.NewGuid():N}.tmp");
        var temporaryFileExists = false;
        try
        {
            var output = session.Run(() => new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None));
            temporaryFileExists = true;
            try
            {
                Transfer(input, output, session, stoppingToken);
            }
            finally
            {
                session.Run(output.Dispose);
            }

            stoppingToken.ThrowIfCancellationRequested();
            session.Run(() =>
            {
                File.SetCreationTimeUtc(temporaryPath, createdAt);
                File.SetLastWriteTimeUtc(temporaryPath, modifiedAt);
                File.Move(temporaryPath, destination, overwrite: true);
                temporaryFileExists = false;
                if ((attributes & (FileAttributes.Hidden | FileAttributes.ReadOnly | FileAttributes.System)) != 0)
                    File.SetAttributes(destination, attributes);
            });
            return length;
        }
        finally
        {
            if (temporaryFileExists)
            {
                try
                {
                    session.Run(() => File.Delete(temporaryPath));
                }
                catch
                {
                    // Preserve the original failure instead of masking it during temp cleanup.
                }
            }
        }
    }

    private static void Transfer(FileStream input, FileStream output, ISmbSession session, CancellationToken stoppingToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (true)
            {
                stoppingToken.ThrowIfCancellationRequested();
                var count = input.Read(buffer, 0, buffer.Length);
                if (count == 0)
                    break;

                session.Run(() => output.Write(buffer, 0, count));
            }
            session.Run(() => output.Flush(flushToDisk: true));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
