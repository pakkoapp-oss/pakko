using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Archiver.Core.Services;
using Archiver.Core.Services.Sandbox;
using Microsoft.Win32.SafeHandles;

namespace Archiver.Core.IO;

/// <summary>One entry of a <see cref="HeldFolder"/>, as its listing told it. On a share <c>Number</c> is its volume and file number,
/// by which it is known again when opened; null on a local volume, and on a share that tells none.</summary>
internal readonly record struct HeldEntry(string Name, FileAttributes Attributes, long CreationFileTime, (uint Volume, ulong Number)? Number = null)
{
    public bool IsFolder => (Attributes & FileAttributes.Directory) != 0;
}

/// <summary>What a removal may do, and who watches it.</summary>
/// <param name="TakeBack">An entry whose DACL lets the user nothing is given back to its owner and removed
/// (T-F527); only for a sandbox quarantine.</param>
/// <param name="IsOurs">Asked of the handle of the entry to remove, not of what is in it; null: not asked.</param>
/// <param name="Removing">Called with each entry's name as it is about to be removed, and for a folder in one with "/"
/// before it once it is open and not listed yet, after it once it is empty; null outside tests.</param>
internal readonly record struct HeldRemoval(bool TakeBack, Func<SafeFileHandle, bool>? IsOurs = null, Action<string>? Removing = null);

/// <summary>
/// T-F659: a folder held open, listed and emptied through its handle. Every entry is opened by its name
/// relative to the handle of the folder it is in, and never through a link, so an account that may write
/// there cannot steer the removal to another folder by swapping one on the way, or by making one a junction
/// in place: by path, each step asks Windows for the whole path again. The same way as Rust's
/// remove_dir_all since CVE-2022-21658. On a share the server takes the whole path of each open and follows
/// a junction on the way, so there an entry is removed only when the file number of what was opened is the one the
/// folder's listing gave. Only for Pakko's own temporary entries (<see cref="TempOwner"/>).
/// </summary>
internal sealed partial class HeldFolder : IDisposable
{
    private readonly SafeFileHandle _handle;
    private uint? _shareVolume; // the volume's serial number on a share that tells file numbers, null otherwise
    private bool _listedNumbers;
    private bool _olderDelete; // the volume was found not to know FileDispositionInfoEx: not asked again

    private HeldFolder(SafeFileHandle handle)
    {
        _shareVolume = PathIdentity.IsRemote(handle) ? PathIdentity.FileNumberOf(handle)?.Volume : null;
        _handle = handle;
    }

    public void Dispose() => _handle.Dispose();

    /// <summary>For tests: a share whose redirector does not know the listing with file numbers.</summary>
    internal bool NumberedListingRefused { get; set; }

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
    /// Removes <paramref name="listed"/>, a folder with everything in it, a link as the link, and a read-only file
    /// too. What cannot be removed does not stop the rest; the first such error is thrown at the end, as
    /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>. False, with nothing removed, when
    /// <see cref="HeldRemoval.IsOurs"/> refuses it; an entry already gone is removed.
    /// </summary>
    public bool Remove(HeldEntry listed, in HeldRemoval how)
    {
        if (listed.Name.Length == 0)
            throw new IOException("An entry without a name would be the folder itself.");
        how.Removing?.Invoke(listed.Name);
        HeldEntry found;
        using (SafeFileHandle? entry = OpenListed(_handle, listed, ReadAttributes | (how.IsOurs is null ? 0 : ReadControl), 0))
        {
            if (entry is null)
                return true;
            if (how.IsOurs is { } isOurs && !isOurs(entry))
                return false;
            found = listed with { Attributes = File.GetAttributes(entry), Number = _shareVolume is not null ? PathIdentity.FileNumberOf(entry) ?? listed.Number : null };
            if (IsPlainFolder(found.Attributes))
            {
                // Through the entry's own handle: what was judged is what is emptied.
                using SafeFileHandle? folder = OpenToList(entry, found with { Name = "" }, how.TakeBack);
                if (folder is not null)
                    Empty(folder, how);
            }
        }
        Delete(_handle, found, how.TakeBack);
        return true;
    }

    /// <summary><see cref="Remove(HeldEntry, in HeldRemoval)"/> for an entry known by its name alone.</summary>
    public bool Remove(string name, in HeldRemoval how) => Remove(new HeldEntry(name, default, 0), how);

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
                if (RemoveNext(levels, level, buffer, how, ref first))
                    continue;
                if (levels.Count == 1)
                    break; // the top's own handle and name are the caller's
                levels.Pop().Folder.Dispose();
                try
                {
                    how.Removing?.Invoke(level.Entry.Name + "/");
                    Delete(levels.Peek().Folder, level.Entry, how.TakeBack);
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

    // The next entry of the level on top: removed, or entered when it is a folder. False once nothing is left in
    // the level, or it cannot be listed; an entry that stays does not stop the next.
    private bool RemoveNext(Stack<Level> levels, Level level, byte[] buffer, in HeldRemoval how, ref Exception? first)
    {
        bool listed = false;
        try
        {
            // A buffer may hold "." and ".." alone: that is not the end of the folder.
            while (level.Pending.Count == 0 && NextEntries(level.Folder, buffer) is { } entries)
                entries.ForEach(level.Pending.Enqueue);
            listed = true;
            if (!level.Pending.TryDequeue(out HeldEntry entry))
                return false;
            how.Removing?.Invoke(entry.Name);
            if (!IsPlainFolder(entry.Attributes))
            {
                Delete(level.Folder, entry, how.TakeBack);
            }
            else if (OpenToList(level.Folder, entry, how.TakeBack) is { } folder)
            {
                levels.Push(new Level(folder, entry));
                how.Removing?.Invoke("/" + entry.Name);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            first ??= ex;
            return listed;
        }
    }

    private static bool IsPlainFolder(FileAttributes attributes) =>
        (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    private static SafeFileHandle? OpenToList(SafeFileHandle parent, HeldEntry entry, bool takeBack)
    {
        try
        {
            return OpenListed(parent, entry, ListDirectory | Synchronize, SynchronousIoNonAlert);
        }
        catch (UnauthorizedAccessException) when (takeBack && GiveBack(parent, entry))
        {
            return OpenListed(parent, entry, ListDirectory | Synchronize, SynchronousIoNonAlert);
        }
    }

    private void Delete(SafeFileHandle parent, HeldEntry entry, bool takeBack)
    {
        try
        {
            DeleteOnce(parent, entry);
        }
        catch (UnauthorizedAccessException) when (takeBack && GiveBack(parent, entry))
        {
            DeleteOnce(parent, entry);
        }
    }

    // T-F527: a compromised sandboxed run can leave a folder or file whose DACL lets the user nothing (the
    // sandbox's own SID only); the token's default owner owns it (measured), and an owner may always write the
    // DACL. NtOpenFile asks for that right alone, where CreateFileW adds SYNCHRONIZE and FILE_READ_ATTRIBUTES,
    // which such a DACL denies. A link is given back as itself, never what it leads to. An OWNER RIGHTS
    // entry takes the right away too: then it stays, and only an administrator can remove it (measured).
    private static bool GiveBack(SafeFileHandle parent, HeldEntry listed)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        using SafeFileHandle? entry = OpenListed(parent, listed, ReadControl | WriteDac, 0);
        return entry is not null && QuarantineAcl.GiveBackIfOwned(entry);
    }

    // By name again, as the parent's DACL may allow what the entry's own does not. Were it swapped since,
    // only the one entry now of that name goes, never what is in it or behind it; on a share, none.
    private void DeleteOnce(SafeFileHandle parent, HeldEntry entry)
    {
        bool readOnly = (entry.Attributes & FileAttributes.ReadOnly) != 0;
        // On a share one handle does it all: each open is another chance to be led elsewhere.
        bool mayClear = readOnly && (_olderDelete || _shareVolume is not null);
        using SafeFileHandle? file = OpenListed(parent, entry, DeleteAccess | (mayClear ? ReadAttributes | WriteAttributes : 0), 0);
        if (file is null)
            return;
        int error = ErrorNotSupported;
        if (!_olderDelete)
        {
            // POSIX: the name goes at once, though a virus scanner still has the file open, so its folder can
            // go too. A read-only file goes without its flag being cleared, which another name of it would lose too.
            error = MarkDeleted(file, FileDispositionInfoExClass, DispositionDelete | DispositionPosix | DispositionIgnoreReadOnly);
            _olderDelete = error is ErrorInvalidFunction or ErrorNotSupported or ErrorInvalidParameter;
        }
        if (_olderDelete)
        {
            // FAT, exFAT and shares know only the older request, which refuses a read-only file.
            if (readOnly)
            {
                using SafeFileHandle? flags = mayClear ? null : OpenListed(parent, entry, ReadAttributes | WriteAttributes, 0);
                ClearReadOnly(flags ?? file);
            }
            error = MarkDeleted(file, FileDispositionInfoClass, DispositionDelete);
        }
        if (error != 0)
            throw ErrorFor(error, entry.Name);
    }

    // The Windows error, or 0. The older class reads the first byte alone.
    private static int MarkDeleted(SafeFileHandle file, int infoClass, uint flags) =>
        SetFileInformationByHandle(file, infoClass, ref Unsafe.As<uint, byte>(ref flags), sizeof(uint)) ? 0 : Marshal.GetLastPInvokeError();

    private static void ClearReadOnly(SafeFileHandle file)
    {
        FileAttributes rest = File.GetAttributes(file) & ~FileAttributes.ReadOnly;
        File.SetAttributes(file, rest == 0 ? FileAttributes.Normal : rest); // by handle, 0 means "leave them as they are"
    }

    // OpenIn, and on a share only what the listing told: another file number is another file, reached through a
    // folder swapped for a junction since.
    private static SafeFileHandle? OpenListed(SafeFileHandle parent, HeldEntry listed, uint access, uint options)
    {
        if (listed.Number is not { } number)
            return OpenIn(parent, listed.Name, access, options);
        SafeFileHandle? opened = OpenIn(parent, listed.Name, access | ReadAttributes, options);
        try
        {
            if (opened is not null && PathIdentity.FileNumberOf(opened) != number)
                throw new IOException($"'{listed.Name}' is no longer the entry that was listed.");
            SafeFileHandle? same = opened;
            opened = null;
            return same;
        }
        finally
        {
            opened?.Dispose();
        }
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
                RootDirectory = parent.DangerousGetHandle(), // NOSONAR: S3869 - struct field, pinned by DangerousAddRef until NtOpenFile returns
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

    // The next buffer of entries; null at the end.
    private List<HeldEntry>? NextEntries(SafeFileHandle folder, byte[] buffer, string? pattern = null) =>
        ReadListing(folder, buffer, pattern) ? EntriesIn(buffer, _shareVolume) : null;

    // False at the end of the folder.
    private bool ReadListing(SafeFileHandle folder, byte[] buffer, string? pattern)
    {
        nint wanted = 0;
        try
        {
            if (pattern is not null)
                wanted = UnicodeStringOf(pattern);
            int status = List(folder, buffer, wanted);
            // Some redirectors do not know the listing with file numbers: asked of the first listing alone, so an
            // error in passing never ends the check.
            if (_shareVolume is not null && !_listedNumbers && status is StatusInvalidInfoClass or StatusInvalidParameter
                or StatusNotSupported or StatusNotImplemented or StatusInvalidDeviceRequest or StatusInvalidLevel)
            {
                _shareVolume = null;
                status = List(folder, buffer, wanted);
            }
            _listedNumbers |= _shareVolume is not null && status >= 0;
            if (status is StatusNoMoreFiles or StatusNoSuchFile)
                return false;
            if (status < 0)
                throw ErrorFor((int)RtlNtStatusToDosError(status), "");
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(wanted);
        }
    }

    // FILE_FULL_DIR_INFORMATION (ntifs.h): NextEntryOffset at 0, CreationTime at 8, FileAttributes at 56,
    // FileNameLength at 60, FileName at 68. On a share (volume given) FILE_ID_FULL_DIR_INFORMATION: the same, with
    // FileId at 72 and FileName at 80.
    private static List<HeldEntry> EntriesIn(byte[] buffer, uint? volume)
    {
        int nameOffset = volume is null ? ListedNameOffset : NumberedNameOffset;
        var entries = new List<HeldEntry>();
        for (int offset = 0; ;)
        {
            if (offset < 0 || offset > buffer.Length - nameOffset)
                throw new IOException("The folder's listing is malformed.");
            ReadOnlySpan<byte> entry = buffer.AsSpan(offset);
            uint next = BinaryPrimitives.ReadUInt32LittleEndian(entry);
            uint nameBytes = BinaryPrimitives.ReadUInt32LittleEndian(entry[60..]);
            if (nameBytes > (uint)(entry.Length - nameOffset) || next > (uint)entry.Length)
                throw new IOException("The folder's listing is malformed.");
            string name = Encoding.Unicode.GetString(entry.Slice(nameOffset, (int)nameBytes));
            if (name is not ("." or ".."))
            {
                entries.Add(new HeldEntry(name, (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(entry[56..]), BinaryPrimitives.ReadInt64LittleEndian(entry[8..]),
                    ListedNumber(entry, volume)));
            }
            if (next == 0)
                return entries;
            offset += (int)next;
        }
    }

    private static (uint Volume, ulong Number)? ListedNumber(ReadOnlySpan<byte> entry, uint? volume) =>
        volume is { } on ? PathIdentity.FileNumber(on, BinaryPrimitives.ReadUInt64LittleEndian(entry[72..])) : null;

    private int List(SafeFileHandle folder, byte[] buffer, nint pattern)
    {
        if (NumberedListingRefused && _shareVolume is not null)
            return StatusInvalidInfoClass;
        int infoClass = _shareVolume is null ? FileFullDirectoryInformation : FileIdFullDirectoryInformation;
        return NtQueryDirectoryFile(folder, 0, 0, 0, out _, ref buffer[0], (uint)buffer.Length, infoClass, returnSingleEntry: 0, pattern, restartScan: 0);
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
    private const int NumberedNameOffset = 80;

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
    private const int FileIdFullDirectoryInformation = 38;
    private const int FileDispositionInfoExClass = 21;
    private const uint DispositionDelete = 0x1;
    private const uint DispositionPosix = 0x2;
    private const uint DispositionIgnoreReadOnly = 0x10;
    private const int StatusNoMoreFiles = unchecked((int)0x80000006);
    private const int StatusNotImplemented = unchecked((int)0xC0000002);
    private const int StatusInvalidInfoClass = unchecked((int)0xC0000003);
    private const int StatusInvalidParameter = unchecked((int)0xC000000D);
    private const int StatusInvalidDeviceRequest = unchecked((int)0xC0000010);
    private const int StatusNotSupported = unchecked((int)0xC00000BB);
    private const int StatusInvalidLevel = unchecked((int)0xC0000148);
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
