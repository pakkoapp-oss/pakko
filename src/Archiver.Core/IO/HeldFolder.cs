using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Archiver.Core.Services;
using Archiver.Core.Services.Sandbox;
using Microsoft.Win32.SafeHandles;

namespace Archiver.Core.IO;

/// <summary>One entry of a <see cref="HeldFolder"/>, as its listing told it.</summary>
internal readonly record struct HeldEntry(string Name, FileAttributes Attributes, long CreationFileTime)
{
    public bool IsFolder => (Attributes & FileAttributes.Directory) != 0;
}

/// <summary>What a removal may do, and who watches it.</summary>
/// <param name="TakeBack">An entry whose DACL lets the user nothing is given back to its owner and removed
/// (T-F527); only for a sandbox quarantine.</param>
/// <param name="IsOurs">Asked of the handle of the entry to remove, not of what is in it; null: not asked.</param>
/// <param name="Removing">Called with each entry's name as it is about to be removed; null outside tests.</param>
internal readonly record struct HeldRemoval(bool TakeBack, Func<SafeFileHandle, bool>? IsOurs = null, Action<string>? Removing = null);

/// <summary>
/// T-F659: a folder held open, listed and emptied through its handle. Every entry is opened by its name
/// relative to the handle of the folder it is in, and never through a link, so an account that may write
/// there cannot steer the removal to another folder by swapping one on the way, or by making one a junction
/// in place: by path, each step asks Windows for the whole path again. The same way as Rust's
/// remove_dir_all since CVE-2022-21658. That holds on a local volume; on a share the server takes the whole path
/// of each open. Only for Pakko's own temporary entries (<see cref="TempOwner"/>).
/// </summary>
internal sealed partial class HeldFolder : IDisposable
{
    private readonly SafeFileHandle _handle;
    private bool _olderDelete; // the volume was found not to know FileDispositionInfoEx: not asked again

    private HeldFolder(SafeFileHandle handle) => _handle = handle;

    public void Dispose() => _handle.Dispose();

    /// <summary>Opens the folder at <paramref name="literalPath"/>, a <c>\\?\</c> path, or the one a link there
    /// leads to, to remove an entry of it; null when it is not there. Throws <see cref="IOException"/> or
    /// <see cref="UnauthorizedAccessException"/>.</summary>
    public static HeldFolder? OpenToRemove(string literalPath) => Open(literalPath, ReadAttributes, 0);

    /// <summary><see cref="OpenToRemove"/>, to list it too.</summary>
    /// <param name="literalPath">A <c>\\?\</c> path.</param>
    /// <param name="asItself">A link is opened as the link; its owner can then be asked (<see cref="Allows"/>).</param>
    public static HeldFolder? OpenToSweep(string literalPath, bool asItself) =>
        Open(literalPath, ListDirectory | Synchronize | ReadAttributes | (asItself ? ReadControl : 0), asItself ? OpenReparsePoint : 0);

    private static HeldFolder? Open(string literalPath, uint access, uint flags)
    {
        SafeFileHandle handle = CreateFileW(literalPath, access, FileShareAll, 0, OpenExisting, BackupSemantics | flags, 0);
        if (!handle.IsInvalid)
            return new HeldFolder(handle);
        int error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        return IsGone(error) ? null : throw ErrorFor(error, literalPath);
    }

    public bool IsLink => (File.GetAttributes(_handle) & FileAttributes.ReparsePoint) != 0;

    public bool Allows(Func<SafeFileHandle, bool> check) => check(_handle);

    /// <summary>The folder's entries, read from its handle a buffer at a time.</summary>
    /// <param name="prefix">Only the names that begin so; empty for all. Windows picks them: among 20,000 others
    /// that takes 0.3 ms, reading them all 23 ms.</param>
    public IEnumerable<HeldEntry> Entries(string prefix)
    {
        byte[] buffer = new byte[ListingBytes];
        while (NextEntries(_handle, buffer, prefix.Length == 0 ? null : prefix + "*") is { } entries)
        {
            foreach (HeldEntry entry in entries)
                yield return entry;
        }
    }

    /// <summary>
    /// Removes the entry <paramref name="name"/>, a folder with everything in it, a link as the link, and a
    /// read-only file too. What cannot be removed does not stop the rest; the first such error is thrown at
    /// the end, as <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>. False, with nothing
    /// removed, when <see cref="HeldRemoval.IsOurs"/> refuses it; an entry already gone is removed.
    /// </summary>
    public bool Remove(string name, in HeldRemoval how)
    {
        if (name.Length == 0)
            throw new IOException("An entry without a name would be the folder itself.");
        how.Removing?.Invoke(name);
        FileAttributes attributes;
        using (SafeFileHandle? entry = OpenIn(_handle, name, ReadAttributes | (how.IsOurs is null ? 0 : ReadControl), 0))
        {
            if (entry is null)
                return true;
            if (how.IsOurs is { } isOurs && !isOurs(entry))
                return false;
            attributes = File.GetAttributes(entry);
            if (IsPlainFolder(attributes))
            {
                // Through the entry's own handle: what was judged is what is emptied.
                using SafeFileHandle? folder = OpenToList(entry, "", how.TakeBack);
                if (folder is not null)
                    Empty(folder, how);
            }
        }
        Delete(_handle, name, attributes, how.TakeBack);
        return true;
    }

    // A folder being emptied: its handle, and what is left of the entries last read from it.
    private sealed record Level(SafeFileHandle Folder, HeldEntry Entry)
    {
        public Queue<HeldEntry> Pending { get; } = new();
    }

    // Depth first, with a stack of its own: a tree can be deeper than a thread's stack. One open handle per
    // level, never one per subfolder. Each folder is read once: entries added meanwhile leave it not empty.
    private void Empty(SafeFileHandle top, in HeldRemoval how)
    {
        Exception? first = null;
        byte[] buffer = new byte[ListingBytes];
        var levels = new Stack<Level>();
        levels.Push(new Level(top, default));
        try
        {
            while (levels.TryPeek(out Level? level))
            {
                bool listed = false;
                try
                {
                    if (level.Pending.Count == 0 && NextEntries(level.Folder, buffer) is { } entries)
                        entries.ForEach(level.Pending.Enqueue);
                    listed = true;
                    if (level.Pending.TryDequeue(out HeldEntry entry))
                    {
                        how.Removing?.Invoke(entry.Name);
                        if (!IsPlainFolder(entry.Attributes))
                            Delete(level.Folder, entry.Name, entry.Attributes, how.TakeBack);
                        else if (OpenToList(level.Folder, entry.Name, how.TakeBack) is { } folder)
                            levels.Push(new Level(folder, entry));
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    first ??= ex;
                    // An entry that stays does not stop the next; a folder that cannot be listed is left.
                    if (listed)
                        continue;
                }

                if (levels.Count == 1)
                    break; // the top's own handle and name are the caller's
                levels.Pop().Folder.Dispose();
                try
                {
                    Delete(levels.Peek().Folder, level.Entry.Name, level.Entry.Attributes, how.TakeBack);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    first ??= ex;
                }
            }
        }
        finally
        {
            while (levels.Count > 1)
                levels.Pop().Folder.Dispose();
        }
        if (first is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(first);
    }

    private static bool IsPlainFolder(FileAttributes attributes) =>
        (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    private static SafeFileHandle? OpenToList(SafeFileHandle parent, string name, bool takeBack)
    {
        try
        {
            return OpenIn(parent, name, ListDirectory | Synchronize, SynchronousIoNonAlert);
        }
        catch (UnauthorizedAccessException) when (takeBack && GiveBack(parent, name))
        {
            return OpenIn(parent, name, ListDirectory | Synchronize, SynchronousIoNonAlert);
        }
    }

    private void Delete(SafeFileHandle parent, string name, FileAttributes attributes, bool takeBack)
    {
        try
        {
            DeleteOnce(parent, name, attributes);
        }
        catch (UnauthorizedAccessException) when (takeBack && GiveBack(parent, name))
        {
            DeleteOnce(parent, name, attributes);
        }
    }

    // T-F527: a compromised sandboxed run can leave a folder or file whose DACL lets the user nothing (the
    // sandbox's own SID only); the token's default owner owns it (measured), and an owner may always write the
    // DACL. NtOpenFile asks for that right alone, where CreateFileW adds SYNCHRONIZE and FILE_READ_ATTRIBUTES,
    // which such a DACL denies. A link is given back as itself, never what it leads to. An OWNER RIGHTS entry takes the right away too: then it stays, and only an
    // administrator can remove it (measured).
    private static bool GiveBack(SafeFileHandle parent, string name)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        using SafeFileHandle? entry = OpenIn(parent, name, ReadControl | WriteDac, 0);
        return entry is not null && QuarantineAcl.GiveBackIfOwned(entry);
    }

    // By name again, as the parent's DACL may allow what the entry's own does not. Were it swapped since,
    // only the one entry now of that name goes, never what is in it or behind it.
    private void DeleteOnce(SafeFileHandle parent, string name, FileAttributes attributes)
    {
        int error = ErrorNotSupported;
        if (!_olderDelete)
        {
            // POSIX: the name goes at once, though a virus scanner still has the file open, so its folder can
            // go too. A read-only file goes without its flag being cleared, which another name of it would lose too.
            error = MarkDeleted(parent, name, FileDispositionInfoExClass, DispositionDelete | DispositionPosix | DispositionIgnoreReadOnly);
            _olderDelete = error is ErrorInvalidFunction or ErrorNotSupported or ErrorInvalidParameter;
        }
        if (_olderDelete)
        {
            // FAT, exFAT and shares know only the older request, which refuses a read-only file.
            if ((attributes & FileAttributes.ReadOnly) != 0)
                ClearReadOnly(parent, name);
            error = MarkDeleted(parent, name, FileDispositionInfoClass, DispositionDelete);
        }
        if (error != 0)
            throw ErrorFor(error, name);
    }

    // The Windows error, or 0, also when the entry is gone. The older class reads the first byte alone.
    private static int MarkDeleted(SafeFileHandle parent, string name, int infoClass, uint flags)
    {
        using SafeFileHandle? entry = OpenIn(parent, name, DeleteAccess, 0);
        return entry is null || SetFileInformationByHandle(entry, infoClass, ref Unsafe.As<uint, byte>(ref flags), sizeof(uint))
            ? 0
            : Marshal.GetLastPInvokeError();
    }

    private static void ClearReadOnly(SafeFileHandle parent, string name)
    {
        using SafeFileHandle? entry = OpenIn(parent, name, ReadAttributes | WriteAttributes, 0);
        if (entry is null)
            return;
        FileAttributes rest = File.GetAttributes(entry) & ~FileAttributes.ReadOnly;
        File.SetAttributes(entry, rest == 0 ? FileAttributes.Normal : rest); // by handle, 0 means "leave them as they are"
    }

    // Opens one entry of the folder parent has open (parent itself by an empty name), a link as the link;
    // null when it is gone. A name with a separator would be a path, which no listing gives; none is longer
    // than a UNICODE_STRING holds.
    private static SafeFileHandle? OpenIn(SafeFileHandle parent, string name, uint access, uint options)
    {
        if (name.Contains('\\') || name.Contains('/') || name.Length > short.MaxValue / sizeof(char))
            throw new IOException($"'{name}' is not the name of an entry.");

        nint nameOf = 0;
        bool held = false;
        try
        {
            nameOf = UnicodeStringOf(name);
            parent.DangerousAddRef(ref held);
            // Not OBJ_CASE_INSENSITIVE: the names are the listing's own, and a case-sensitive folder may hold
            // two that differ only in case.
            var attributes = new ObjectAttributes
            {
                Length = (uint)Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = parent.DangerousGetHandle(),
                ObjectName = nameOf,
                Attributes = ObjectDontReparse,
            };
            int status = NtOpenFile(out SafeFileHandle handle, access, attributes, out _, FileShareAll, options | OpenReparsePoint);
            if (status >= 0)
                return handle;
            handle.Dispose();
            int error = (int)RtlNtStatusToDosError(status);
            return status == StatusDeletePending || IsGone(error) ? null : throw ErrorFor(error, name);
        }
        finally
        {
            if (held)
                parent.DangerousRelease();
            Marshal.FreeHGlobal(nameOf);
        }
    }

    // A UNICODE_STRING (Length and MaximumLength in bytes, then the pointer, aligned) with its characters
    // right after it, in one allocation the caller frees.
    private static nint UnicodeStringOf(string name)
    {
        int header = 2 * nint.Size;
        short bytes = (short)(name.Length * sizeof(char)); // OpenIn refuses a longer name
        nint block = Marshal.AllocHGlobal(header + bytes);
        Marshal.WriteInt16(block, 0, bytes);
        Marshal.WriteInt16(block, sizeof(short), bytes);
        Marshal.WriteIntPtr(block, nint.Size, block + header);
        Marshal.Copy(name.ToCharArray(), 0, block + header, name.Length);
        return block;
    }

    private static bool IsGone(int error) => error is ErrorFileNotFound or ErrorPathNotFound;

    // The next buffer of entries; null at the end. FILE_FULL_DIR_INFORMATION (ntifs.h): NextEntryOffset at 0,
    // CreationTime at 8, FileAttributes at 56, FileNameLength at 60, FileName at 68.
    private static List<HeldEntry>? NextEntries(SafeFileHandle folder, byte[] buffer, string? pattern = null)
    {
        nint wanted = 0;
        try
        {
            if (pattern is not null)
                wanted = UnicodeStringOf(pattern);
            int status = NtQueryDirectoryFile(folder, 0, 0, 0, out _, ref buffer[0], (uint)buffer.Length, FileFullDirectoryInformation, returnSingleEntry: 0, wanted, restartScan: 0);
            if (status is StatusNoMoreFiles or StatusNoSuchFile)
                return null;
            if (status < 0)
                throw ErrorFor((int)RtlNtStatusToDosError(status), "");
        }
        finally
        {
            Marshal.FreeHGlobal(wanted);
        }
        var entries = new List<HeldEntry>();
        for (int offset = 0; ;)
        {
            if (offset < 0 || offset > buffer.Length - ListedNameOffset)
                throw new IOException("The folder's listing is malformed.");
            ReadOnlySpan<byte> entry = buffer.AsSpan(offset);
            uint next = BinaryPrimitives.ReadUInt32LittleEndian(entry);
            uint nameBytes = BinaryPrimitives.ReadUInt32LittleEndian(entry[60..]);
            if (nameBytes > (uint)(entry.Length - ListedNameOffset) || next > (uint)entry.Length)
                throw new IOException("The folder's listing is malformed.");
            string name = Encoding.Unicode.GetString(entry.Slice(ListedNameOffset, (int)nameBytes));
            if (name is not ("." or ".."))
                entries.Add(new HeldEntry(name, (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(entry[56..]), BinaryPrimitives.ReadInt64LittleEndian(entry[8..])));
            if (next == 0)
                return entries;
            offset += (int)next;
        }
    }

    private static Exception ErrorFor(int error, string name)
    {
        string message = $"{Marshal.GetPInvokeErrorMessage(error)} '{name}'";
        return error == ErrorAccessDenied
            ? new UnauthorizedAccessException(message)
            : new IOException(message, unchecked((int)0x80070000) | error);
    }

    private const int ListingBytes = 64 * 1024;
    private const int ListedNameOffset = 68;

    private const uint ListDirectory = 0x0001;
    private const uint ReadAttributes = 0x0080;
    private const uint WriteAttributes = 0x0100;
    private const uint DeleteAccess = 0x00010000;
    private const uint ReadControl = 0x00020000;
    private const uint WriteDac = 0x00040000;
    private const uint Synchronize = 0x00100000;
    private const uint FileShareAll = 7;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000; // the same value for CreateFileW and NtOpenFile
    private const uint SynchronousIoNonAlert = 0x00000020;
    private const uint ObjectDontReparse = 0x00001000;
    private const int FileDispositionInfoClass = 4;
    private const int FileFullDirectoryInformation = 2;
    private const int FileDispositionInfoExClass = 21;
    private const uint DispositionDelete = 0x1;
    private const uint DispositionPosix = 0x2;
    private const uint DispositionIgnoreReadOnly = 0x10;
    private const int StatusNoMoreFiles = unchecked((int)0x80000006);
    private const int StatusNoSuchFile = unchecked((int)0xC000000F);
    private const int StatusDeletePending = unchecked((int)0xC0000056);
    private const int ErrorInvalidFunction = 1;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorNotSupported = 50;
    private const int ErrorInvalidParameter = 87;

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public uint Length;
        public nint RootDirectory;
        public nint ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor;
        public nint SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public nint Status;
        public nuint Information;
    }

    [LibraryImport("ntdll.dll")]
    private static partial int NtOpenFile(out SafeFileHandle file, uint access, in ObjectAttributes attributes, out IoStatusBlock ioStatus, uint share, uint options);

    [LibraryImport("ntdll.dll")]
    private static partial int NtQueryDirectoryFile(SafeFileHandle folder, nint completed, nint apcRoutine, nint apcContext, out IoStatusBlock ioStatus,
        ref byte buffer, uint size, int infoClass, byte returnSingleEntry, nint fileName, byte restartScan);

    [LibraryImport("ntdll.dll")]
    private static partial uint RtlNtStatusToDosError(int status);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string fileName, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref byte info, uint size);
}
