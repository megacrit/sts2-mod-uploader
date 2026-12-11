using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace ModUploader;

/// <summary>
/// The hash the review service files an upload under. It has to match what the service computes
/// from the files Steam hands it: SHA-256 over one record per file, sorted by the UTF-8 bytes of
/// the path relative to the content folder (with forward slashes). A record is the path length
/// (8 bytes, big-endian), the path, the file size (8 bytes, big-endian) and the file's SHA-256.
/// </summary>
public static class ContentKey
{
    /// <summary>The hash as 64 lowercase hex characters or null if the folder holds a symbolic link.</summary>
    public static string? FromDirectory(DirectoryInfo content)
    {
        List<(byte[] Path, FileInfo File)> files = [];

        foreach (FileSystemInfo entry in content.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            if (entry.LinkTarget != null || entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return null;
            }

            if (entry is FileInfo file)
            {
                string relative = Path.GetRelativePath(content.FullName, file.FullName).Replace(Path.DirectorySeparatorChar, '/');
                files.Add((Encoding.UTF8.GetBytes(relative), file));
            }
        }

        files.Sort((a, b) => a.Path.AsSpan().SequenceCompareTo(b.Path));

        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> number = stackalloc byte[8];

        foreach ((byte[] path, FileInfo file) in files)
        {
            using FileStream stream = file.OpenRead();
            byte[] fileHash = SHA256.HashData(stream);

            BinaryPrimitives.WriteUInt64BigEndian(number, (ulong)path.Length);
            hash.AppendData(number);
            hash.AppendData(path);
            BinaryPrimitives.WriteUInt64BigEndian(number, (ulong)stream.Length);
            hash.AppendData(number);
            hash.AppendData(fileHash);
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }
}
