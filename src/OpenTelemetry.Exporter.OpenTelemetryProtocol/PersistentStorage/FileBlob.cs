// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics.CodeAnalysis;
using OpenTelemetry.Internal;
using OpenTelemetry.PersistentStorage.Abstractions;

namespace OpenTelemetry.PersistentStorage.FileSystem;

/// <summary>
/// The <see cref="FileBlob"/> allows to save a blob
/// in file storage.
/// </summary>

#if BUILDING_INTERNAL_PERSISTENT_STORAGE
internal sealed class FileBlob : PersistentBlob
#else
public class FileBlob : PersistentBlob
#endif
{
    private readonly DirectorySizeTracker? directorySizeTracker;
    private readonly Func<bool>? isDirectoryTrusted;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileBlob"/>
    /// class.
    /// </summary>
    /// <param name="fullPath">Absolute file path of the blob.</param>
    public FileBlob(string fullPath)
        : this(fullPath, null)
    {
    }

    internal FileBlob(string fullPath, DirectorySizeTracker? directorySizeTracker, Func<bool>? isDirectoryTrusted = null)
    {
        this.FullPath = fullPath;
        this.directorySizeTracker = directorySizeTracker;
        this.isDirectoryTrusted = isDirectoryTrusted;
    }

    public string FullPath { get; private set; }

    protected override bool OnTryRead([NotNullWhen(true)] out byte[]? buffer)
    {
        try
        {
            // The directory is verified before blobs are listed, but it could have been replaced by another user since
            // then, so nothing is read from a directory that can no longer be trusted.
            if (this.isDirectoryTrusted?.Invoke() == false)
            {
                buffer = null;
                return false;
            }

            buffer = PersistentStorageHelper.ReadAllBytes(this.FullPath, this.directorySizeTracker?.MaxSizeInBytes ?? int.MaxValue);

            // The directory is verified again after the content was read, as it could have been replaced while the file
            // was being opened. The check judges whatever is at the path of the directory when it is made, which could be
            // a directory that has since been created in place of the one the content was read from, so the blob must
            // also still exist. A blob that has been moved or removed in the meantime, such as one whose lease was
            // released by the storage maintenance, is not read.
            if (this.isDirectoryTrusted is { } isDirectoryTrusted && (!isDirectoryTrusted() || !File.Exists(this.FullPath)))
            {
                buffer = null;
                return false;
            }
        }
        catch (Exception ex)
        {
            PersistentStorageEventSource.Log.CouldNotReadFileBlob(this.FullPath, ex);
            buffer = null;
            return false;
        }

        return true;
    }

    protected override bool OnTryWrite(byte[] buffer, int leasePeriodMilliseconds = 0)
    {
        Guard.ThrowIfNull(buffer);

        return this.OnTryWriteSpan(buffer.AsSpan(), leasePeriodMilliseconds);
    }

    protected override bool OnTryWriteSpan(ReadOnlySpan<byte> buffer, int leasePeriodMilliseconds)
    {
        // A blob that is larger than the maximum size of the storage is never read, so it is rejected before the
        // content of an existing blob is replaced, as otherwise the blob would be left with content that is unreadable.
        if (this.directorySizeTracker is { } tracker && buffer.Length > tracker.MaxSizeInBytes)
        {
            PersistentStorageEventSource.Log.CouldNotWriteFileBlob(
                this.FullPath,
                new IOException($"The content of {buffer.Length} bytes is larger than the maximum size of the storage of {tracker.MaxSizeInBytes} bytes."));
            return false;
        }

        // Nothing is written to, or replaced in, a directory that can no longer be trusted
        if (this.isDirectoryTrusted?.Invoke() == false)
        {
            return false;
        }

        // If the blob has already been written, its content is replaced. Any leases are removed from its name
        // first, so that leases are never nested and the existing blob is not left behind alongside the new one.
        var released = PersistentStorageHelper.RemoveLeases(this.FullPath);
        var destination = released;

        // The temporary file is given a new name with the current time, rather than being named after the blob, as the
        // storage maintenance times temporary files out using the timestamp in their name. A temporary file named after
        // a blob that was created, or whose lease expired, before the write timeout could otherwise be removed while it
        // is still being written to, such as when an existing blob is written to again.
        var path = PersistentStorageHelper.GetUniqueFilePath(this.FullPath, ".blob.tmp");
        long replacedSize;

        try
        {
            PersistentStorageHelper.WriteAllBytes(path, buffer);

            if (leasePeriodMilliseconds > 0)
            {
                var timestamp = DateTime.UtcNow + TimeSpan.FromMilliseconds(leasePeriodMilliseconds);
                destination += $"@{PersistentStorageHelper.FormatTimestamp(timestamp)}.lock";
            }

            try
            {
                replacedSize = this.MoveIntoPlace(path, destination);
            }
            catch (IOException)
            {
                // The lease may have expired and been released by the storage maintenance while the blob was
                // being moved into place, so try again now that the blob's existing file has been moved.
                replacedSize = this.MoveIntoPlace(path, destination);
            }
        }
        catch (Exception ex)
        {
            PersistentStorageEventSource.Log.CouldNotWriteFileBlob(path, ex);
            return false;
        }

        this.FullPath = destination;
        this.directorySizeTracker?.FileAdded(buffer.Length);

        if (replacedSize > 0)
        {
            this.directorySizeTracker?.FileRemoved(replacedSize);
        }

        return true;
    }

    protected override bool OnTryLease(int leasePeriodMilliseconds)
    {
        // The directory is verified before blobs are listed, but it could have been replaced by another user since then,
        // so the blob is only leased if the directory can still be trusted. Otherwise, a file that has been put in place
        // of the blob, such as a symbolic link to a file elsewhere, could be acted upon.
        if (this.isDirectoryTrusted?.Invoke() == false)
        {
            return false;
        }

        var leaseTimestamp = DateTime.UtcNow + TimeSpan.FromMilliseconds(leasePeriodMilliseconds);
        var path = PersistentStorageHelper.RemoveLeases(this.FullPath) + $"@{PersistentStorageHelper.FormatTimestamp(leaseTimestamp)}.lock";

        try
        {
            PersistentStorageHelper.RenameFile(this.FullPath, path);
        }
        catch (Exception ex)
        {
            PersistentStorageEventSource.Log.CouldNotLeaseFileBlob(this.FullPath, ex);
            return false;
        }

        this.FullPath = path;

        return true;
    }

    protected override bool OnTryDelete()
    {
        // As when the blob is leased, nothing is claimed or removed from a directory that can no longer be trusted
        if (this.isDirectoryTrusted?.Invoke() == false)
        {
            return false;
        }

        try
        {
            // If the lease has expired and the blob has been released by the storage maintenance, it is no longer
            // removed, as it may now be leased by another reader, and the file is claimed before it is removed so
            // that the blob cannot be released between it being found and removed and then be left behind.
            var fileSize = PersistentStorageHelper.RemoveClaimedFile(PersistentStorageHelper.ClaimFile(this.FullPath));
            this.directorySizeTracker?.FileRemoved(fileSize);
        }
        catch (Exception ex)
        {
            PersistentStorageEventSource.Log.CouldNotDeleteFileBlob(this.FullPath, ex);
            return false;
        }

        return true;
    }

    private long MoveIntoPlace(string path, string destination)
    {
        // The blob's existing file, if any, is either at its current path or, if its lease has expired and been
        // released by the storage maintenance since it was leased, at its name with one or more of its leases removed.
        var existing = new FileInfo(this.FullPath);

        if (!existing.Exists)
        {
            foreach (var releasedPath in PersistentStorageHelper.GetReleasedPaths(this.FullPath))
            {
                var released = new FileInfo(releasedPath);

                if (released.Exists)
                {
                    existing = released;
                    break;
                }
            }
        }

        if (!existing.Exists)
        {
            File.Move(path, destination);
            return 0;
        }

        if (string.Equals(existing.FullName, Path.GetFullPath(destination), StringComparison.Ordinal))
        {
            var replacedSize = existing.Length;
            File.Replace(path, destination, destinationBackupFileName: null);
            return replacedSize;
        }

        // The existing file is claimed before the new content is moved into place, rather than being removed afterwards.
        // Once the new content has been moved into place with a lease, the existing file could be leased or removed by
        // another reader, and the new lease could then expire and be released by the storage maintenance to the name the
        // existing file was found at, so removing the file with that name afterwards could remove the new content instead.
        var claimedPath = PersistentStorageHelper.ClaimFile(existing.FullName);

        try
        {
            File.Move(path, destination);
        }
        catch (Exception)
        {
            // Restore the existing file so that the blob's content is not lost if the new content could not be moved into place
            try
            {
                File.Move(claimedPath, existing.FullName);
            }
            catch (Exception ex)
            {
                PersistentStorageEventSource.Log.PersistentStorageException(nameof(FileBlob), $"Could not restore blob {existing.FullName} from {claimedPath}", ex);
            }

            throw;
        }

        return PersistentStorageHelper.RemoveClaimedFile(claimedPath);
    }
}
