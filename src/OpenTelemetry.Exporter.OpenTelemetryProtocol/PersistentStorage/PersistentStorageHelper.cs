// Copyright The OpenTelemetry Authors
// SPDX-License-Identifier: Apache-2.0

#if NET
using System.Formats.Tar;
#endif
using System.Globalization;
using System.Runtime.CompilerServices;
#if !NETFRAMEWORK
using System.Runtime.InteropServices;
#endif
#if NET
using System.Runtime.Versioning;
#endif

namespace OpenTelemetry.PersistentStorage.FileSystem;

internal static class PersistentStorageHelper
{
    // The component only creates files with these lowercase extensions, so they are compared ordinally so that
    // files that only differ by case, which are distinct files on case-sensitive file systems, are left alone.
    private const string BlobExtension = ".blob";
    private const string LeaseExtension = ".lock";
    private const string TemporaryExtension = ".tmp";
    private const string TimestampFormat = "yyyy-MM-ddTHHmmss.fffffffZ";
    private const int GuidLength = 32;

#if NET
    private const int MaximumSymbolicLinks = 40;
    private const int MaximumEntryArchiveLength = 64 * 1024;
    private const int RootUserId = 0;
    private const UnixFileMode GroupOrOtherWrite = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    // U+FFFD, which replaces each byte of a path that could not be decoded
    private const char ReplacementCharacter = (char)0xFFFD;

    // The layout of a tar header block (see TarHeader in System.Formats.Tar)
    private const int TarBlockLength = 512;
    private const int TarHeaderUserIdOffset = 108;
    private const int TarHeaderSizeOffset = 124;
    private const int TarHeaderSizeLength = 12;
    private const int TarHeaderTypeFlagOffset = 156;
#endif

    private static readonly TimeSpan MaximumPastTimestampOffset = TimeSpan.FromDays(100 * 365);
    private static readonly TimeSpan MaximumFutureTimestampOffset = TimeSpan.FromDays(365);

#if NET
    /// <summary>
    /// The user IDs that are also reported as the owners of entries that are owned by other users.
    /// </summary>
    [Flags]
    internal enum OwnerVerificationFlags
    {
        /// <summary>No user ID is ambiguous.</summary>
        None = 0,

        /// <summary>The user ID of the current user is ambiguous.</summary>
        CurrentUser = 1,

        /// <summary>The user ID of root is ambiguous.</summary>
        Root = 2,
    }
#endif

    internal static void RemoveExpiredBlob(DateTime retentionDeadline, string filePath)
    {
        if (filePath.EndsWith(BlobExtension, StringComparison.Ordinal) && IsBlobFileName(Path.GetFileName(filePath)))
        {
            var fileDateTime = GetBlobCreationTime(filePath);
            if (fileDateTime < retentionDeadline)
            {
                try
                {
                    File.Delete(filePath);
                    PersistentStorageEventSource.Log.PersistentStorageInformation(nameof(PersistentStorageHelper), "Removing blob as retention deadline expired");
                }
                catch (Exception ex)
                {
                    PersistentStorageEventSource.Log.CouldNotRemoveExpiredBlob(filePath, ex);
                }
            }
        }
    }

    internal static bool RemoveExpiredLease(DateTime leaseDeadline, string filePath)
    {
        var success = false;

        if (filePath.EndsWith(LeaseExtension, StringComparison.Ordinal) && IsLeaseFileName(Path.GetFileName(filePath)))
        {
            var fileDateTime = GetDateTimeFromLeaseName(filePath);

            // A lease can be held for at most int.MaxValue milliseconds (just under 25 days), so a lease that expires
            // further in the future than a legacy timestamp, such as because the clock has since been changed, has been
            // abandoned. Leases with legacy timestamps in the past have already expired.
            if (fileDateTime < leaseDeadline || IsFarFutureTimestamp(fileDateTime))
            {
                var directory = Path.GetDirectoryName(filePath);
                var fileName = Path.GetFileName(filePath);

#if NET11_0_OR_GREATER
                var atSignIndex = fileName.LastIndexOf('@', StringComparison.Ordinal);
#else
                var atSignIndex = fileName.LastIndexOf('@');
#endif

                if (atSignIndex == -1)
                {
                    return false;
                }

                var newFileName = fileName.Substring(0, atSignIndex);
                var newFilePath = string.IsNullOrEmpty(directory)
                    ? newFileName
                    : Path.Combine(directory, newFileName);

                try
                {
                    File.Move(filePath, newFilePath);
                    success = true;
                }
                catch (Exception ex)
                {
                    PersistentStorageEventSource.Log.CouldNotRemoveExpiredLease(filePath, newFilePath, ex);
                }
            }
        }

        return success;
    }

    internal static bool RemoveTimedOutTmpFiles(DateTime timeoutDeadline, string filePath)
    {
        var success = false;

        if (filePath.EndsWith(TemporaryExtension, StringComparison.Ordinal) && IsTemporaryFileName(Path.GetFileName(filePath)))
        {
            var fileDateTime = GetDateTimeFromTemporaryFileName(filePath);
            if (fileDateTime < timeoutDeadline)
            {
                try
                {
                    File.Delete(filePath);
                    success = true;
                    PersistentStorageEventSource.Log.PersistentStorageInformation(nameof(PersistentStorageHelper), "File write exceeded timeout. Dropping telemetry");
                }
                catch (Exception ex)
                {
                    PersistentStorageEventSource.Log.CouldNotRemoveTimedOutTmpFile(filePath, ex);
                }
            }
        }

        return success;
    }

    internal static void RemoveExpiredBlobs(string directoryPath, long retentionPeriodInMilliseconds, long writeTimeoutInMilliseconds)
    {
        var currentUtcDateTime = DateTime.UtcNow;

        var leaseDeadline = currentUtcDateTime;
        var retentionDeadline = currentUtcDateTime - TimeSpan.FromMilliseconds(retentionPeriodInMilliseconds);
        var timeoutDeadline = currentUtcDateTime - TimeSpan.FromMilliseconds(writeTimeoutInMilliseconds);

        foreach (var file in Directory.EnumerateFiles(directoryPath).OrderByDescending(filename => filename))
        {
            var success = RemoveTimedOutTmpFiles(timeoutDeadline, file);

            if (success)
            {
                continue;
            }

            success = RemoveExpiredLease(leaseDeadline, file);

            if (!success)
            {
                RemoveExpiredBlob(retentionDeadline, file);
            }
        }
    }

    internal static void WriteAllBytes(string path, ReadOnlySpan<byte> buffer)
    {
#if NET
        var options = new FileStreamOptions
        {
            Access = FileAccess.Write,
            Mode = FileMode.Create,
            Share = FileShare.None,
        };

        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var stream = new FileStream(path, options);
        stream.Write(buffer);
#else
        File.WriteAllBytes(path, buffer.ToArray());
#endif
    }

    /// <summary>
    /// Reads the contents of a blob.
    /// </summary>
    /// <remarks>
    /// The storage directory only ever contains regular files written by this component, and no blob is ever larger than
    /// the maximum size of the storage or empty. Anything else, such as a symbolic link to a file elsewhere, or a device
    /// or named pipe that may never stop being read from, or block when opened, is not read.
    /// </remarks>
    /// <param name="path">The path of the blob.</param>
    /// <param name="maxLength">The maximum length of the blob.</param>
    /// <returns>The contents of the blob.</returns>
    /// <exception cref="IOException">The blob is not a regular file, is empty or is larger than <paramref name="maxLength"/>.</exception>
    internal static byte[] ReadAllBytes(string path, long maxLength)
    {
        var file = new FileInfo(path);

#if NET
        // FileAttributes.ReparsePoint is not used, as it is also set for files that are not links, such as OneDrive files
        if (file.LinkTarget != null)
        {
            throw new IOException($"The blob '{path}' is a link.");
        }
#endif

        if (file.Length <= 0 || file.Length > maxLength)
        {
            throw new IOException($"The blob '{path}' has an invalid length of {file.Length} bytes.");
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

        var length = stream.Length;

        if (length <= 0 || length > maxLength)
        {
            throw new IOException($"The blob '{path}' has an invalid length of {length} bytes.");
        }

        var buffer = new byte[length];
        var offset = 0;

        while (offset < buffer.Length)
        {
            var read = stream.Read(buffer, offset, buffer.Length - offset);

            if (read == 0)
            {
                throw new EndOfStreamException($"The blob '{path}' was truncated while it was being read.");
            }

            offset += read;
        }

        return buffer;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void RemoveFile(string fileName, out long fileSize)
    {
        var fileInfo = new FileInfo(fileName);
        fileSize = fileInfo.Length;
        fileInfo.Delete();
    }

    /// <summary>
    /// Claims the file of a blob so that it can no longer be leased, released or removed by anything else.
    /// </summary>
    /// <remarks>
    /// The file is claimed by atomically moving it to a new name. Otherwise the storage maintenance could release its
    /// lease, or another reader could lease it, between it being found and acted upon. The new name is that of a
    /// temporary file, so if the claimed file is not removed or restored, the storage maintenance will remove it later.
    /// </remarks>
    /// <param name="filePath">The path of the file to claim.</param>
    /// <returns>The path of the claimed file.</returns>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    internal static string ClaimFile(string filePath)
    {
        var claimedPath = GetUniqueFilePath(filePath, ".blob.tmp");

        RenameFile(filePath, claimedPath);

        return claimedPath;
    }

    /// <summary>
    /// Renames a file to a new name in the same directory that is not used by any other file.
    /// </summary>
    /// <remarks>
    /// On .NET on non-Windows platforms, <see cref="File.Move(string, string)"/> copies the file if it can neither be
    /// renamed nor hard linked, such as when it belongs to another user in a directory that has the sticky bit set. The
    /// copy follows symbolic links, so the content of the file that a link refers to could be copied. The overwrite
    /// overload skips that fallback for permission errors. Check for an existing destination before using that overload
    /// because lease names with the same expiry can collide. As with the non-overwriting overload on Unix, the check
    /// and the rename are separate file system operations.
    /// </remarks>
    /// <param name="filePath">The path of the file to rename.</param>
    /// <param name="newFilePath">The new path of the file, which must be in the same directory and must not exist.</param>
    internal static void RenameFile(string filePath, string newFilePath)
    {
#if NET
        if (!OperatingSystem.IsWindows())
        {
            if (Path.Exists(newFilePath)
                && !string.Equals(Path.GetFullPath(filePath), Path.GetFullPath(newFilePath), StringComparison.Ordinal))
            {
                throw new IOException($"The destination '{newFilePath}' already exists.");
            }

            File.Move(filePath, newFilePath, overwrite: true);
            return;
        }
#endif

        File.Move(filePath, newFilePath);
    }

    /// <summary>
    /// Removes a file that was claimed using <see cref="ClaimFile"/>.
    /// </summary>
    /// <remarks>
    /// The file is measured and removed after it is claimed. As removing a file that does not exist succeeds, a file that
    /// was not claimed first could be reported as removed while still being left behind with its lease released.
    /// </remarks>
    /// <param name="claimedPath">The path of the claimed file to remove.</param>
    /// <returns>The size of the file that was removed, or zero if it could not be removed.</returns>
    internal static long RemoveClaimedFile(string claimedPath)
    {
        try
        {
            RemoveFile(claimedPath, out var fileSize);
            return fileSize;
        }
        catch (Exception ex)
        {
            PersistentStorageEventSource.Log.CouldNotDeleteFileBlob(claimedPath, ex);
            return 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static string GetUniqueFileName(string extension)
        => $"{FormatTimestamp(DateTime.UtcNow)}-{Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)}{extension}";

    /// <summary>
    /// Gets a path for a new file in the same directory as the specified file that is named the way temporary files are.
    /// </summary>
    /// <param name="filePath">The path of a file in the directory.</param>
    /// <param name="extension">The extension of the new file.</param>
    /// <returns>The path of the new file.</returns>
    internal static string GetUniqueFilePath(string filePath, string extension)
        => Path.Combine(Path.GetDirectoryName(filePath) ?? string.Empty, GetUniqueFileName(extension));

    /// <summary>
    /// Formats a timestamp for use in the name of a file created by <see cref="FileBlobProvider"/>.
    /// </summary>
    /// <param name="timestamp">The UTC timestamp to format.</param>
    /// <returns>The formatted timestamp.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static string FormatTimestamp(DateTime timestamp)
        => timestamp.ToString(TimestampFormat, CultureInfo.InvariantCulture);

    /// <summary>
    /// Determines whether a file name is the name of a blob created by <see cref="FileBlobProvider"/>.
    /// </summary>
    /// <remarks>
    /// The storage directory can be shared with files that were not created by this component. Only files with the names
    /// this component gives its blobs (<c>{timestamp}-{guid}.blob</c>), and the temporary and lease files derived from them,
    /// may be removed or renamed when the storage is maintained.
    /// </remarks>
    /// <param name="fileName">The file name, without any directory.</param>
    /// <returns><see langword="true"/> if the file name is the name of a blob; otherwise <see langword="false"/>.</returns>
    internal static bool IsBlobFileName(string fileName)
    {
        if (!fileName.EndsWith(BlobExtension, StringComparison.Ordinal))
        {
            return false;
        }

        var name = fileName.Substring(0, fileName.Length - BlobExtension.Length);

#if NET11_0_OR_GREATER
        var dashIndex = name.LastIndexOf('-', StringComparison.Ordinal);
#else
        var dashIndex = name.LastIndexOf('-');
#endif

        // Guid.TryParseExact() ignores leading and trailing whitespace and accepts uppercase hexadecimal digits,
        // so the GUID is matched exactly against the lowercase format that GetUniqueFileName() uses instead.
        return dashIndex > 0
            && name.Length - dashIndex - 1 == GuidLength
            && IsLowercaseHexadecimal(name, dashIndex + 1)
            && IsTimestamp(name.Substring(0, dashIndex));
    }

    internal static string CreateSubdirectory(string path, bool checkPermissions, DirectoryOwnershipChecks? ownershipChecks = null)
    {
        try
        {
#if NET
            // The storage directory holds serialized telemetry that is later replayed by the exporter
            // with its own credentials. Restrict it to the current user so other local users cannot
            // read the stored telemetry or plant blobs that would be sent on the application's behalf.
            // The mode is applied atomically when the directory is created, and the permissions of a
            // directory that already exists (for example one an operator has deliberately configured
            // and shared) are left unchanged. The same applies to every directory in its path that does
            // not exist, as the names of the directories below the retry directory are derived from the
            // exporter's options. On Windows the created directory inherits the parent ACL.
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(path);
            }
            else
            {
                CreatePrivateDirectory(path, checkPermissions, ownershipChecks);

                // A directory that already exists may have been created by another user before the
                // application first started, so nothing is created in it until it has been verified,
                // and it is only used if no other user can change its contents.
                if (checkPermissions)
                {
                    EnsureDirectoryIsPrivate(path, ownershipChecks);
                }
                else
                {
                    PersistentStorageEventSource.Log.PersistentStorageWarning(
                        nameof(PersistentStorageHelper),
                        $"The permissions of directory {path} were not checked.");
                }
            }
#else
            Directory.CreateDirectory(path);
#endif
        }
        catch (Exception ex)
        {
            PersistentStorageEventSource.Log.PersistentStorageException(nameof(PersistentStorageHelper), $"Could not create directory {path}", ex);
            throw;
        }

        return path;
    }

    /// <summary>
    /// Verifies that a directory that was created by <see cref="CreateSubdirectory"/> can still be used, without creating it.
    /// </summary>
    /// <param name="path">The path of the directory.</param>
    /// <param name="checkPermissions">Whether the permissions of the directory are checked.</param>
    /// <param name="ownershipChecks">The inputs used to verify directory ownership, if provided.</param>
    /// <exception cref="UnauthorizedAccessException">The directory could be changed by another user.</exception>
    internal static void VerifyDirectory(string path, bool checkPermissions, DirectoryOwnershipChecks? ownershipChecks = null)
    {
#if NET
        if (checkPermissions && !OperatingSystem.IsWindows())
        {
            EnsureDirectoryIsPrivate(path, ownershipChecks);
        }
#endif
    }

#if NET
    /// <summary>
    /// Gets whether the user ID field of the header of the first entry of a tar archive holds a value.
    /// </summary>
    /// <param name="archive">The archive.</param>
    /// <returns><see langword="true"/> if the field holds a value; otherwise <see langword="false"/>.</returns>
    internal static bool IsUserIdRecorded(ReadOnlySpan<byte> archive)
    {
        long offset = 0;

        while (offset + TarBlockLength <= archive.Length)
        {
            var header = archive.Slice((int)offset, TarBlockLength);

            // The extended headers of the PAX format precede the header of the entry they apply to,
            // and are each followed by their data, which is padded to a whole number of blocks
            if (header[TarHeaderTypeFlagOffset] is not ((byte)'x' or (byte)'g'))
            {
                // The field holds the user ID as octal digits, and is left empty when the user ID is not recorded
                return header[TarHeaderUserIdOffset] is >= (byte)'0' and <= (byte)'7';
            }

            var size = ParseOctal(header.Slice(TarHeaderSizeOffset, TarHeaderSizeLength));

            offset += TarBlockLength + ((size + TarBlockLength - 1) / TarBlockLength * TarBlockLength);
        }

        return false;
    }

    /// <summary>
    /// Determines whether a user ID is also reported as the owner of file system entries that are owned by other users.
    /// </summary>
    /// <remarks>
    /// In a Linux user namespace, such as the one of a container that uses one, the owner of an entry is reported as the
    /// overflow user ID (65534 by default) if it is any user that is not mapped into the namespace, such as another user
    /// of the host that shares a volume with the container. A process that has that user ID cannot tell its own entries
    /// from those of such users by comparing user IDs.
    /// </remarks>
    /// <param name="userId">The user ID of the current user.</param>
    /// <param name="overflowUserId">The overflow user ID, if it could be determined.</param>
    /// <param name="userIdMap">The contents of the <c>uid_map</c> file of the process, if it could be read.</param>
    /// <returns>
    /// <see langword="true"/> if the user ID is, or might be, the overflow user ID and the user ID map might not map
    /// every user ID to itself; otherwise <see langword="false"/>.
    /// </returns>
    internal static bool IsUserIdAmbiguous(int userId, int? overflowUserId, string? userIdMap)
        => (overflowUserId is null || userId == overflowUserId) && (userIdMap is null || !IsIdentityUserIdMap(userIdMap));

    /// <summary>
    /// Determines whether the user ID map of a Linux user namespace maps every user ID to itself.
    /// </summary>
    /// <remarks>
    /// Only the initial user namespace has such a map. Any other map leaves out users, which are all reported as the
    /// overflow user ID.
    /// </remarks>
    /// <param name="map">The contents of the <c>uid_map</c> file of a process.</param>
    /// <returns><see langword="true"/> if every user ID is mapped to itself; otherwise <see langword="false"/>.</returns>
    internal static bool IsIdentityUserIdMap(string map)
    {
        // Each line is formatted as "{first ID in the namespace} {first ID outside the namespace} {count}"
        var values = map.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        return values.Length == 3 && values[0] == "0" && values[1] == "0" && values[2] == "4294967295";
    }

    /// <summary>
    /// Determines whether the current user can change the timestamps of a directory, which is only permitted to its owner.
    /// </summary>
    /// <remarks>
    /// The operating system decides that using the actual owner of the directory, and not the user ID that is reported
    /// for it. The time the directory was last accessed is set to the value it already has, so that the directory is
    /// otherwise left as it is. The permissions are not used, as setting them can change them, such as by clearing the
    /// set-group-ID bit of a directory that belongs to a group that the current user is not a member of.
    /// </remarks>
    /// <param name="path">The path of the directory, which must not be a symbolic link.</param>
    /// <returns><see langword="true"/> if the timestamps could be changed; otherwise <see langword="false"/>.</returns>
    internal static bool CanChangeTimestamps(string path)
    {
        try
        {
            Directory.SetLastAccessTimeUtc(path, Directory.GetLastAccessTimeUtc(path));
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Determines which user IDs are also reported as the owners of file system entries that are owned by other users.
    /// </summary>
    /// <remarks>
    /// Root is trusted unless its user ID is also the overflow user ID, which it is not by default. If the overflow user ID
    /// is not known, root is only treated as ambiguous if the user ID map is known to leave users out, as otherwise
    /// nothing is known about the user namespace (such as when the proc file system is not available) and every path would
    /// be rejected.
    /// </remarks>
    /// <param name="userId">The user ID of the current user.</param>
    /// <param name="overflowUserId">The overflow user ID, if it could be determined.</param>
    /// <param name="userIdMap">The contents of the <c>uid_map</c> file of the process, if it could be read.</param>
    /// <returns>The user IDs whose owners cannot be told apart by comparing user IDs.</returns>
    internal static OwnerVerificationFlags GetOwnerVerification(int userId, int? overflowUserId, string? userIdMap)
    {
        var result = OwnerVerificationFlags.None;

        if (IsUserIdAmbiguous(userId, overflowUserId, userIdMap))
        {
            result |= OwnerVerificationFlags.CurrentUser;
        }

        if (IsUserIdAmbiguous(RootUserId, overflowUserId, userIdMap) && (overflowUserId is not null || userIdMap is not null))
        {
            result |= OwnerVerificationFlags.Root;
        }

        return result;
    }

    /// <summary>
    /// Verifies that a file system entry that is in the path of a directory is owned by the current user or by root, and
    /// that it cannot be used to replace the directory.
    /// </summary>
    /// <param name="path">The path of the entry.</param>
    /// <param name="entry">The entry.</param>
    /// <param name="userId">The user ID of the current user.</param>
    /// <param name="verify">The user IDs that cannot be told apart from those of other users by comparing them.</param>
    /// <param name="ownershipChecks">The inputs used to verify directory ownership, if provided.</param>
    /// <exception cref="UnauthorizedAccessException">The entry could be changed by another user.</exception>
    internal static void VerifyAncestor(
        string path,
        PosixTarEntry entry,
        int userId,
        OwnerVerificationFlags verify,
        DirectoryOwnershipChecks? ownershipChecks = null)
    {
        // Root is trusted, unless its user ID is also reported for the users that are not mapped into a user namespace
        var isTrustedRoot = entry.Uid == RootUserId && !verify.HasFlag(OwnerVerificationFlags.Root);

        if (!isTrustedRoot && !IsOwnedByCurrentUser(path, entry, userId, verify.HasFlag(OwnerVerificationFlags.CurrentUser), ownershipChecks))
        {
            throw new UnauthorizedAccessException($"The path '{path}' is owned by another user.");
        }

        if (entry.EntryType == TarEntryType.SymbolicLink)
        {
            // The permissions of a symbolic link are not used, and only the owner of the directory that
            // contains it can replace it.
            return;
        }

        if (entry.EntryType != TarEntryType.Directory)
        {
            throw new IOException($"The path '{path}' is not a directory.");
        }

        // The sticky bit (such as on /tmp) does not make a directory safe to traverse. Another user can still replace
        // an entry they own in it, and the entry is read before its owner is known (see GetFileSystemEntry).
        if ((entry.Mode & GroupOrOtherWrite) != 0)
        {
            throw new UnauthorizedAccessException($"The directory '{path}' can be written to by other users.");
        }
    }

    /// <summary>
    /// Determines whether a file system entry is owned by the current user.
    /// </summary>
    /// <param name="path">The path of the entry.</param>
    /// <param name="entry">The entry.</param>
    /// <param name="userId">The user ID of the current user.</param>
    /// <param name="verifyOwner">
    /// Whether the user ID of the current user is also reported for other users (see <see cref="IsUserIdAmbiguous"/>),
    /// so that the current user must also be able to change the timestamps of the entry (see <see cref="CanChangeTimestamps"/>).
    /// </param>
    /// <param name="ownershipChecks">The inputs used to verify directory ownership, if provided.</param>
    /// <returns><see langword="true"/> if the entry is owned by the current user; otherwise <see langword="false"/>.</returns>
    internal static bool IsOwnedByCurrentUser(
        string path,
        PosixTarEntry entry,
        int userId,
        bool verifyOwner,
        DirectoryOwnershipChecks? ownershipChecks = null)
    {
        if (entry.Uid != userId)
        {
            return false;
        }

        // A symbolic link is not verified any further. Only the owner of the directory that contains it can replace it,
        // and that directory is verified before the link is, so it is not one that another user can change.
        return !verifyOwner
            || entry.EntryType == TarEntryType.SymbolicLink
            || (ownershipChecks is null ? CanChangeTimestamps(path) : ownershipChecks.CanChangeTimestamps(path));
    }
#endif

    internal static DateTime GetDateTimeFromBlobName(string filePath)
    {
        var fileName = GetFileNameWithoutExtension(filePath);

#if NET11_0_OR_GREATER
        var dashIndex = fileName.LastIndexOf('-', StringComparison.Ordinal);
#else
        var dashIndex = fileName.LastIndexOf('-');
#endif

        if (dashIndex == -1)
        {
            return DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
        }

        var timestamp = fileName.Substring(0, dashIndex);

        return Parse(timestamp);
    }

    /// <summary>
    /// Gets when a blob was created.
    /// </summary>
    /// <remarks>
    /// The creation time is determined from the blob's name, unless the name contains a legacy timestamp, in which
    /// case the time that the blob was last written to is used instead.
    /// </remarks>
    /// <param name="filePath">The path of the blob.</param>
    /// <returns>The UTC time that the blob was created.</returns>
    internal static DateTime GetBlobCreationTime(string filePath)
        => GetLastWriteTimeIfLegacy(filePath, GetDateTimeFromBlobName(filePath));

    /// <summary>
    /// Removes any leases from the name of a blob.
    /// </summary>
    /// <param name="filePath">The path of the blob, which may be leased.</param>
    /// <returns>The path of the blob without any leases.</returns>
    internal static string RemoveLeases(string filePath)
    {
        var fileName = Path.GetFileName(filePath);
        var name = fileName;

        while (TryRemoveLease(name, out var withoutLease))
        {
            name = withoutLease;
        }

        if (string.Equals(name, fileName, StringComparison.Ordinal))
        {
            return filePath;
        }

        var directory = Path.GetDirectoryName(filePath);

        return string.IsNullOrEmpty(directory) ? name : Path.Combine(directory, name);
    }

    /// <summary>
    /// Gets the paths that a leased blob would have as each of its leases are released, from the last lease to the first.
    /// </summary>
    /// <param name="filePath">The path of the blob, which may be leased.</param>
    /// <returns>The paths of the blob with one or more of its leases removed, ending with its path without any leases.</returns>
    internal static List<string> GetReleasedPaths(string filePath)
    {
        var paths = new List<string>();
        var directory = Path.GetDirectoryName(filePath);
        var name = Path.GetFileName(filePath);

        while (TryRemoveLease(name, out var withoutLease))
        {
            name = withoutLease;
            paths.Add(string.IsNullOrEmpty(directory) ? name : Path.Combine(directory, name));
        }

        return paths;
    }

    internal static DateTime GetDateTimeFromLeaseName(string filePath)
    {
        var fileName = GetFileNameWithoutExtension(filePath);

        var startIndex =
#if NET11_0_OR_GREATER
            fileName.LastIndexOf('@', StringComparison.Ordinal)
#else
            fileName.LastIndexOf('@')
#endif
             + 1;

        var timestamp = fileName.Substring(startIndex);

        return Parse(timestamp);
    }

    private static DateTime GetDateTimeFromTemporaryFileName(string filePath)
    {
        // Temporary files are given a new name with the time they were created, but previous versions named them after
        // the blob ({blob}.tmp), or after its lease ({blob}@{timestamp}.lock.tmp) when a leased blob was written to. The
        // write to a leased blob may still be in progress while the lease is held, so those temporary files are timed
        // out relative to when the lease expires rather than when the blob was created.
        var fileName = GetFileNameWithoutExtension(filePath);

        var timestamp = fileName.EndsWith(LeaseExtension, StringComparison.Ordinal)
            ? GetDateTimeFromLeaseName(fileName)
            : GetDateTimeFromBlobName(fileName);

        return GetLastWriteTimeIfLegacy(filePath, timestamp);
    }

    private static DateTime GetLastWriteTimeIfLegacy(string filePath, DateTime timestamp)
    {
        // DateTime.MinValue indicates that the name does not contain a timestamp at all
        if (timestamp == DateTime.MinValue || !IsLegacyTimestamp(timestamp))
        {
            return timestamp;
        }

        try
        {
            return File.GetLastWriteTimeUtc(filePath);
        }
        catch (Exception)
        {
            return timestamp;
        }
    }

    private static bool IsLegacyTimestamp(DateTime timestamp)
        => IsFarPastTimestamp(timestamp) || IsFarFutureTimestamp(timestamp);

    private static bool IsFarPastTimestamp(DateTime timestamp)
    {
        var now = DateTime.UtcNow;
        return now.Ticks > MaximumPastTimestampOffset.Ticks && timestamp < now - MaximumPastTimestampOffset;
    }

    private static bool IsFarFutureTimestamp(DateTime timestamp)
    {
        var now = DateTime.UtcNow;
        return now < DateTime.MaxValue - MaximumFutureTimestampOffset && timestamp > now + MaximumFutureTimestampOffset;
    }

    private static bool IsTemporaryFileName(string fileName)
    {
        if (!fileName.EndsWith(TemporaryExtension, StringComparison.Ordinal))
        {
            return false;
        }

        var name = fileName.Substring(0, fileName.Length - TemporaryExtension.Length);

        return IsBlobFileName(name) || IsLeaseFileName(name);
    }

    private static bool IsLeaseFileName(string fileName)
    {
        // Lease files are named {blob}@{timestamp}.lock. Writing to a blob that is already leased with
        // a new lease appends a further lease to its name, such as {blob}@{timestamp}.lock@{timestamp}.lock,
        // so every lease is validated back to the name of the blob that the leases were derived from.
        var name = fileName;
        var leases = 0;

        while (TryRemoveLease(name, out var withoutLease))
        {
            name = withoutLease;
            leases++;
        }

        return leases > 0 && IsBlobFileName(name);
    }

    private static bool TryRemoveLease(string fileName, out string withoutLease)
    {
        withoutLease = fileName;

        if (!fileName.EndsWith(LeaseExtension, StringComparison.Ordinal))
        {
            return false;
        }

        var name = fileName.Substring(0, fileName.Length - LeaseExtension.Length);

#if NET11_0_OR_GREATER
        var atSignIndex = name.LastIndexOf('@', StringComparison.Ordinal);
#else
        var atSignIndex = name.LastIndexOf('@');
#endif

        if (atSignIndex <= 0 || !IsTimestamp(name.Substring(atSignIndex + 1)))
        {
            return false;
        }

        withoutLease = name.Substring(0, atSignIndex);
        return true;
    }

    private static bool IsLowercaseHexadecimal(string value, int startIndex)
    {
        for (var i = startIndex; i < value.Length; i++)
        {
            if (!char.IsAsciiHexDigitLower(value[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static string GetFileNameWithoutExtension(string filePath)
    {
        var fileName = Path.GetFileNameWithoutExtension(filePath);

#if !NETFRAMEWORK
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            // Non-Windows platforms will treat the entire path as the file name if it contains Windows
            // path separators, so we need to extract the file name manually from after the last \ character.
#if NET11_0_OR_GREATER
            var startIndex = fileName.LastIndexOf('\\', StringComparison.Ordinal);
#else
            var startIndex = fileName.LastIndexOf('\\');
#endif
            if (startIndex > -1)
            {
                fileName = fileName.Substring(startIndex + 1);
            }
        }
#endif

        return fileName;
    }

    private static bool TryParseTimestamp(string timestamp, out DateTime dateTime)
        => DateTime.TryParseExact(timestamp, TimestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dateTime);

    private static bool IsTimestamp(string timestamp)
        => TryParseTimestamp(timestamp, out _);

    private static DateTime Parse(string timestamp)
    {
        if (TryParseTimestamp(timestamp, out var dateTime))
        {
            return dateTime.ToUniversalTime();
        }

        // In case of failure, return DateTime.MinValue so that the lease file can be removed as expired
        return DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
    }

#if NET
    /// <summary>
    /// Creates a directory, and every directory in its path that does not exist, accessible to the current user only.
    /// </summary>
    /// <remarks>
    /// <see cref="Directory.CreateDirectory(string, UnixFileMode)"/> only applies the mode to the last directory of the
    /// path, and creates any missing parent directories with the default permissions, which leave them accessible to
    /// whichever other users the umask of the process allows. Each directory that does not exist is therefore created
    /// on its own, starting with the first one that is missing. The permissions of directories that already exist
    /// are left unchanged.<para/>
    /// The part of the path that already exists may contain directories or symbolic links that were created by another
    /// user. When the permissions are checked, each directory is therefore only created once the directory it is created
    /// in has been verified in the same way as the path of the storage directory, so that nothing is created in, or
    /// through a symbolic link in, a directory that another user could change. Another user that creates one of the
    /// directories first is detected when the next one is verified.
    /// </remarks>
    /// <param name="path">The path of the directory.</param>
    /// <param name="checkPermissions">Whether the directory each directory is created in is verified first.</param>
    /// <param name="ownershipChecks">The inputs used to verify directory ownership, if provided.</param>
    /// <exception cref="UnauthorizedAccessException">A directory could be changed by another user.</exception>
    [UnsupportedOSPlatform("windows")]
    private static void CreatePrivateDirectory(string path, bool checkPermissions, DirectoryOwnershipChecks? ownershipChecks)
    {
        var missing = new Stack<string>();

        // The path is normalized the same way that the file system APIs normalize it before they use it
        var existing = Path.GetFullPath(path);

        // When the permissions are checked, a symbolic link that cannot be followed is not missing, as nothing can be
        // created in its place. It is left to be refused when the path that contains it is verified. Otherwise, it is
        // left to be refused when it is created, as Directory.CreateDirectory() does for a path that cannot be created.
        while (!Directory.Exists(existing)
            && (!checkPermissions || new DirectoryInfo(existing).LinkTarget == null)
            && Path.GetDirectoryName(existing) is { Length: > 0 } parent)
        {
            missing.Push(existing);
            existing = parent;
        }

        if (missing.Count == 0)
        {
            return;
        }

        var userId = checkPermissions ? GetCurrentUserId() : RootUserId;
        var verify = checkPermissions ? ReadOwnerVerification(userId, ownershipChecks) : OwnerVerificationFlags.None;

        foreach (var directory in missing)
        {
            if (checkPermissions)
            {
                var links = 0;

                ResolveDirectory(Path.GetDirectoryName(directory)!, userId, verify, ownershipChecks, ref links);
            }

            Directory.CreateDirectory(directory, OwnerOnly);
        }
    }

    /// <summary>
    /// Ensures that no user other than the current user (or root) can change the contents of a directory.
    /// </summary>
    /// <remarks>
    /// Every blob in the storage directory is sent with the exporter's credentials, and blobs cannot authenticate
    /// themselves, so the directory has to be the boundary. It must be owned by the current user and must not be writable
    /// by other users. Every directory and symbolic link that is traversed to reach it must also be owned by the current
    /// user or root, and must not be writable by other users, so that no other user can replace the directory, or any
    /// directory it is in, after it has been verified, or replace any of them while it is being read.<para/>
    /// Owners are compared by user ID, which is not enough to identify the current user where the user ID of the current
    /// user is also reported for the owners that are not mapped into a Linux user namespace (see
    /// <see cref="IsUserIdAmbiguous"/>). There, the current user must also be able to do something to each directory
    /// that only its owner is permitted to do (see <see cref="CanChangeTimestamps"/>).
    /// </remarks>
    /// <param name="path">The path of the directory.</param>
    /// <param name="ownershipChecks">The inputs used to verify directory ownership, if provided.</param>
    /// <exception cref="UnauthorizedAccessException">The directory could be changed by another user.</exception>
    private static void EnsureDirectoryIsPrivate(string path, DirectoryOwnershipChecks? ownershipChecks)
    {
        var userId = GetCurrentUserId();
        var verify = ReadOwnerVerification(userId, ownershipChecks);
        var links = 0;

        // The path is normalized the same way that the file system APIs normalize it before they use it
        var directory = ResolveDirectory(Path.GetFullPath(path), userId, verify, ownershipChecks, ref links);
        var entry = GetFileSystemEntry(directory);

        if (!IsOwnedByCurrentUser(directory, entry, userId, verify.HasFlag(OwnerVerificationFlags.CurrentUser), ownershipChecks))
        {
            throw new UnauthorizedAccessException($"The directory '{path}' is not owned by the current user.");
        }

        if ((entry.Mode & GroupOrOtherWrite) != 0)
        {
            throw new UnauthorizedAccessException($"The directory '{path}' can be written to by other users.");
        }
    }

    private static string ResolveDirectory(
        string path,
        int userId,
        OwnerVerificationFlags verify,
        DirectoryOwnershipChecks? ownershipChecks,
        ref int links)
    {
        var current = Path.GetPathRoot(path)!;

        VerifyAncestor(current, GetFileSystemEntry(current), userId, verify, ownershipChecks);

        foreach (var name in path.Substring(current.Length).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if (name == ".")
            {
                continue;
            }

            if (name == "..")
            {
                // Only the target of a symbolic link can still contain '..', which the operating system resolves relative to
                // the directory it has resolved so far. The current directory has no symbolic links in its path, so its
                // parent is the directory that '..' refers to.
                current = Path.GetDirectoryName(current) ?? current;
                continue;
            }

            var candidate = Path.Combine(current, name);
            var entry = GetFileSystemEntry(candidate);

            VerifyAncestor(candidate, entry, userId, verify, ownershipChecks);

            if (entry.EntryType == TarEntryType.SymbolicLink)
            {
                if (++links > MaximumSymbolicLinks)
                {
                    throw new IOException($"Too many levels of symbolic links were found resolving '{path}'.");
                }

                // The target of the link is verified instead of the link, so it must be the path the operating system
                // resolves the link to, which it is not if it could not be decoded
                if (entry.LinkName.Contains(ReplacementCharacter, StringComparison.Ordinal))
                {
                    throw new IOException($"The target of the symbolic link '{candidate}' could not be read.");
                }

                // A relative link target is relative to the directory that contains the link
                current = ResolveDirectory(Path.Combine(current, entry.LinkName), userId, verify, ownershipChecks, ref links);
            }
            else
            {
                current = candidate;
            }
        }

        return current;
    }

    private static OwnerVerificationFlags ReadOwnerVerification(int userId, DirectoryOwnershipChecks? ownershipChecks)
    {
        if (!OperatingSystem.IsLinux())
        {
            return OwnerVerificationFlags.None;
        }

        var readProcFile = ownershipChecks?.ReadProcFile ?? File.ReadAllText;
        int? overflowUserId = null;

        try
        {
            // A user ID is unsigned, and is held the same way as the owner of an entry (see GetFileSystemEntry)
            if (uint.TryParse(readProcFile("/proc/sys/kernel/overflowuid").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                overflowUserId = unchecked((int)value);
            }
        }
        catch (Exception)
        {
            // The proc file system is not available
        }

        // Only the overflow user ID, which is not known if it is not found, can be ambiguous, so nothing else needs to be read
        if (overflowUserId is not null && userId != overflowUserId && overflowUserId != RootUserId)
        {
            return OwnerVerificationFlags.None;
        }

        string? userIdMap = null;

        try
        {
            userIdMap = readProcFile("/proc/self/uid_map");
        }
        catch (Exception)
        {
            // The proc file system is not available, so users that are not mapped cannot be ruled out
        }

        return GetOwnerVerification(userId, overflowUserId, userIdMap);
    }

    private static int GetCurrentUserId()
    {
        if (Environment.IsPrivilegedProcess)
        {
            return RootUserId;
        }

        // .NET has no API that returns the user ID of the process. On Linux, it is read from the process' status.
        if (TryGetUserIdFromProcFileSystem(out var userId))
        {
            return userId;
        }

        // Otherwise, a directory is created for the purpose and its owner is used. The directory is created with a unique
        // name in the current user's temporary directory, so no other user can replace it before its owner is read.
        var directory = Directory.CreateTempSubdirectory("otel-");

        try
        {
            return GetFileSystemEntry(directory.FullName).Uid;
        }
        finally
        {
            directory.Delete();
        }
    }

    private static bool TryGetUserIdFromProcFileSystem(out int userId)
    {
        userId = default;

        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        try
        {
            // The line is formatted as "Uid:\t{real}\t{effective}\t{saved}\t{file system}"
            foreach (var line in File.ReadLines("/proc/self/status"))
            {
                if (line.StartsWith("Uid:", StringComparison.Ordinal))
                {
                    var values = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

                    // A user ID is unsigned, and is held the same way as the owner of an entry (see GetFileSystemEntry)
                    if (values.Length > 2
                        && uint.TryParse(values[2], NumberStyles.None, CultureInfo.InvariantCulture, out var value))
                    {
                        userId = unchecked((int)value);
                        return true;
                    }

                    return false;
                }
            }
        }
        catch (Exception)
        {
            // The proc file system is not available
        }

        return false;
    }

    private static PosixTarEntry GetFileSystemEntry(string path)
    {
        // Only directories and symbolic links are expected, so the entry is not read if it is anything else. Otherwise,
        // the contents of a regular file would be copied into the archive below.
        var attributes = File.GetAttributes(path);

        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
        {
            throw new IOException($"The path '{path}' is not a directory.");
        }

        // .NET has no API that returns the owner of a file system entry, but tar archives record the owner, permissions
        // and type of each entry they contain, and TarWriter reads them from the file system without following symbolic
        // links. The entry is written to an in-memory archive and then read back. The PAX format is used so that user IDs
        // which do not fit in the header can be represented. The path could be replaced by a regular file after its
        // attributes were read above, whose contents would then be copied into the archive, so the size of the archive is
        // bounded. An entry for a directory or a symbolic link is a few kilobytes at most (the target of a link can be up
        // to 4 KiB long). The path could also be replaced by something which blocks when it is opened, such as a named
        // pipe, which is why no entry is read in a directory that other users can write to (see VerifyAncestor).
        using var stream = new BoundedMemoryStream(MaximumEntryArchiveLength);

        using (var writer = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(path, entryName: "entry");
        }

        stream.Position = 0;

        using var reader = new TarReader(stream);

        var entry = reader.GetNextEntry() as PosixTarEntry
            ?? throw new IOException($"The owner of '{path}' could not be determined.");

        // Some versions of .NET do not record a user ID of 2^31 or more in the archive at all, which is then read back as
        // the user ID of root. The owner of an entry is held as a signed integer, so such a user ID is held as a negative
        // number, which is only ever compared for equality.
        if (entry.Uid == RootUserId && !IsUserIdRecorded(stream.GetBuffer().AsSpan(0, (int)stream.Length)))
        {
            throw new IOException($"The owner of '{path}' could not be determined.");
        }

        return entry;
    }

    private static long ParseOctal(ReadOnlySpan<byte> field)
    {
        long value = 0;

        foreach (var digit in field)
        {
            if (digit is < (byte)'0' or > (byte)'7')
            {
                break;
            }

            value = (value * 8) + (digit - '0');
        }

        return value;
    }
#endif

    internal sealed class DirectoryOwnershipChecks(Func<string, string> readProcFile, Func<string, bool> canChangeTimestamps)
    {
        internal Func<string, string> ReadProcFile { get; } = readProcFile;

        internal Func<string, bool> CanChangeTimestamps { get; } = canChangeTimestamps;
    }
}
