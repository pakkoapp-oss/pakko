using Archiver.Core.Models;

namespace Archiver.Core.Services;

/// <summary>
/// The English template of every <see cref="MessageCode"/> (T-F209) — the one place Core's
/// user-visible English text is written. Frontends translate these templates; their placeholders
/// ({0}, {1}) must stay the same.
/// </summary>
public static class MessageTemplates
{
    // T-F297: {0} is the text as Windows wrote it, {1} its code ("0x8007007B").
    private const string SystemErrorTemplate = "{0} ({1})";

    private static readonly Dictionary<MessageCode, string> Templates = new()
    {
        [MessageCode.None] = "{0}",

        [MessageCode.SourceNotFound] = "Source path does not exist: {0}",
        [MessageCode.NothingToArchive] = "Nothing to compress: {0}",
        [MessageCode.SourceNamePartsInvalid] = "'{0}' cannot be stored in the archive under that part of its path.",
        [MessageCode.SourceNamesOverlap] = "'{0}' would be stored inside '{1}' in the archive, as '{2}'.",
        [MessageCode.ArchiveNameReserved] = "'{0}' is a name Windows reserves for a device; no archive was created.",
        [MessageCode.CannotAccessFile] = "Cannot access file: {0}",
        [MessageCode.AccessDenied] = "Access denied: {0}",
        [MessageCode.LinkNotArchived] = "Symbolic links and NTFS junctions are not archived.",
        [MessageCode.FolderLinkNotFollowed] = "NTFS junctions and directory symbolic links are not followed during compression.",
        [MessageCode.ReparsePointNotArchived] = "Symbolic links and reparse points are not archived.",
        [MessageCode.ArchiveAlreadyExists] = "Archive '{0}' already exists at the destination and was skipped.",
        [MessageCode.CannotCreateArchive] = "Cannot create archive: {0}",
        [MessageCode.AccessDeniedCreatingArchive] = "Access denied creating archive: {0}",
        [MessageCode.UnexpectedError] = "Unexpected error: {0}",
        [MessageCode.UnknownArchivingError] = "Unknown error while compressing.",
        [MessageCode.EntryNameTooLong] = "Entry name is too long for a ZIP archive ({0} bytes as UTF-8; the maximum is {1}).",
        [MessageCode.PasswordNotEntered] = "Archive was not created: no password was entered.",
        [MessageCode.PasswordEmpty] = "Archive was not created: the password is empty.",
        [MessageCode.PasswordUnsupportedCharacters] =
            "Archive was not created: the password may contain only English letters, digits, spaces and " +
            "ASCII punctuation; other ZIP tools such as 7-Zip cannot open an archive protected by any other characters.",
        [MessageCode.PasswordTooLong] =
            "Archive was not created: the password is longer than {0} characters, the most 7-Zip accepts for an AES-encrypted ZIP.",
        [MessageCode.PasswordOnlyForZip] = "Password protection is only available for ZIP archives.",
        [MessageCode.SevenZipEncryptionNotSupported] = "Password protection is not available for 7z archives.",
        [MessageCode.CreationFormatBlocked] = "Creating a {0} archive is blocked by Group Policy.",
        [MessageCode.TarCreationDisabled] = "tar.exe-based archive creation is disabled by Group Policy.",
        [MessageCode.TarCreationFailed] = "tar.exe failed to create archive: {0}",
        [MessageCode.SevenZipWriterUnavailable] = "This system's tar.exe cannot create 7z archives.",
        [MessageCode.TarNameNotRepresentable] =
            "The name '{0}' contains characters that tar.exe cannot handle safely on this system " +
            "(ANSI code page {1}). Use ZIP for this content.",
        [MessageCode.TarListedNameUntrusted] =
            "The name '{0}' cannot be used to pick entries from this archive: tar.exe on this system " +
            "(ANSI code page {1}) lists the archive's names differently from how they are stored. " +
            "Run the operation on the whole archive, without a selection or a filter.",
        [MessageCode.SourceNameTrimmed] =
            "'{0}' ends in a space or a dot, which Windows drops when it opens the name; it was not used.",
        [MessageCode.SourceNameNotUnicode] =
            "'{0}' holds half of a character (an unpaired surrogate), which no archive can store; it was not archived. Rename it.",
        [MessageCode.SingleStreamWithoutChecksum] =
            "'{0}' is a single file compressed with {1}, a format without a checksum: damage to it could not be detected, so Pakko does not open it.",
        [MessageCode.ArchiveFailedItsTest] = "it failed its test, so it was not kept: {0}",
        [MessageCode.ArchiveTestNeedsAFile] = "An archive sent to a stream cannot be tested before it is sent: write it to a file to test it.",
        [MessageCode.TarSignatureInvalid] = "tar.exe failed Authenticode signature verification; refusing to run it.",
        [MessageCode.TarSignatureVerificationFailed] = "'{0}' failed Authenticode signature verification.",

        [MessageCode.NotAnArchiveExtract] = "File is not a recognized archive format and cannot be extracted.",
        [MessageCode.NotAnArchiveTest] = "File is not a recognized archive format and cannot be tested.",
        [MessageCode.NotAnArchiveList] = "File is not a recognized archive format and cannot be listed.",
        [MessageCode.UnsupportedByZipEngine] = "{0} format is not supported. Only ZIP-based formats are supported.",
        [MessageCode.FormatBlocked] = "This archive format ({0}) is blocked by Group Policy.",
        [MessageCode.TarExtractionDisabled] = "tar.exe-based extraction is disabled by Group Policy.",
        [MessageCode.FormatNeedsNewerTar] =
            "{0} requires tar.exe with libarchive >= 3.7.0 (Windows 11 23H2+); this system's tar.exe (version {1}) does not support it.",
        [MessageCode.FormatNotSupportedByTar] = "{0} is not supported by this system's tar.exe (version {1}).",
        [MessageCode.ArchiveFormatNotSupportedByTar] = "This archive format is not supported by this system's tar.exe (version {0}).",
        [MessageCode.TarGaveNoVersion] = "Pakko could not learn what this system's tar.exe supports: it is missing, not signed by Microsoft, or did not answer in time.",
        [MessageCode.ScanFilesMissing] = "Not every file could be taken out of this archive, so not every file was scanned. Files scanned: {0} of {1}.",
        [MessageCode.TarFilesMissing] = "Not every file came out of this archive, so nothing was extracted from it. Files that came out: {0} of {1}.",
        [MessageCode.PasswordProtectedExtract] = "This archive is password-protected and cannot be extracted.",
        [MessageCode.PasswordProtectedTest] = "This archive is password-protected and cannot be tested.",
        [MessageCode.RememberedPasswordDoesNotFit] = "The password applied to the remaining archives does not fit this archive.",
        [MessageCode.PasswordProtectedBrowse] = "This archive is password-protected and cannot be browsed.",
        [MessageCode.PasswordProtectedFormatNotSupported] =
            "This archive is password-protected. Passwords are supported for ZIP archives only.",
        [MessageCode.ZipCorrupted] = "File has ZIP signature but appears corrupted or incomplete.",
        [MessageCode.CannotExtractArchive] = "Cannot extract archive: {0}",
        [MessageCode.AccessDeniedExtractingArchive] = "Access denied extracting archive: {0}",
        [MessageCode.CannotReadArchive] = "Cannot read archive: {0}",
        [MessageCode.TestedStructureOnly] =
            "Only the archive's structure was checked: the contents of files in this format cannot be verified.",
        [MessageCode.EntryNameCollision] =
            "Entry '{0}' has the same name as another entry once decoded; it is not extracted, since one would overwrite the other.",
        [MessageCode.LocalHeaderMismatch] =
            "Entries whose local header does not match the central directory: {0} (first: '{1}'). Other programs may extract different names or data from this archive.",
        [MessageCode.EntryFailed] = "Entry '{0}': {1}",
        [MessageCode.EntryWrongPassword] = "Entry '{0}' could not be decrypted: wrong password.",
        [MessageCode.EntryAuthenticationFailed] = "Entry '{0}' could not be decrypted: authentication failed (corrupted or tampered).",
        [MessageCode.EntryUnsupportedEncryptedMethod] = "Entry '{0}' uses an unsupported compression method under encryption.",
        [MessageCode.InsufficientDiskSpace] =
            "Archive declares {0} bytes uncompressed, but the destination only has {1} bytes free. Extraction was blocked.",
        [MessageCode.ZipBombDeclined] =
            "Suspicious compression ratio ({0}:1, {1} bytes declared). Extraction was declined as a precaution against ZIP bombs.",
        [MessageCode.TarBombDeclined] =
            "Suspicious compression ratio ({0}:1, {1} bytes declared) across the whole archive. " +
            "Extraction was declined as a precaution against decompression bombs.",
        [MessageCode.DestinationFileLocked] = "Cannot write '{0}': destination file is locked by another process.",
        [MessageCode.DestinationIsAFolder] = "Cannot write '{0}': a folder of that name is in the way.",
        [MessageCode.DestinationFolderNameInvalid] = "'{0}' is not a folder name Windows can use.",
        [MessageCode.SingleFileFormatNeedsOneFile] = "{0} compresses a single file: give exactly one file, not a folder or several files.",
        [MessageCode.TarHardLinkPair] = "'{0}' and '{1}' are two names of one file (a hard link). A tar archive would store the second as a link, which Pakko does not extract. Use ZIP or 7z, or leave one of the names out.",
        [MessageCode.AllEntriesSkipped] = "No entries were extracted from this archive — every entry was skipped.",
        [MessageCode.UnsafeEntryPath] = "Entry '{0}' has an unsafe path and was not extracted.",
        [MessageCode.EntryAlternateDataStream] = "Alternate Data Stream entry rejected for security.",
        [MessageCode.EntryReservedName] = "Entry name matches a reserved Windows device name and was skipped.",
        [MessageCode.EntryControlCharacters] = "Entry name contains control characters and was skipped.",
        [MessageCode.CannotExtractEntry] = "Cannot extract '{0}': {1}",
        [MessageCode.EntryThroughReparsePoint] = "Entry path traverses a reparse point (symlink or junction) and was skipped.",
        [MessageCode.FileExistsAtDestination] = "File already exists at destination.",
        [MessageCode.FileWrittenEarlierInThisRun] = "File already exists at destination.",
        [MessageCode.TarExtractionFailed] = "tar.exe extraction failed: {0}",
        [MessageCode.TarUnsafeEntryPath] = "Archive contains an unsafe entry path ('{0}') and cannot be safely extracted.",
        [MessageCode.TarListingInconsistent] = "Archive listing is inconsistent and cannot be safely extracted.",
        [MessageCode.TarSpecialEntry] =
            "Archive contains a symlink, hardlink, device, or other special entry and cannot be safely extracted.",
        [MessageCode.TarDuplicateCopiesNotExtracted] =
            "More copies with this name were not extracted ({0}): only the first and the last copy can be taken out of this archive.",
        [MessageCode.TarSourceNameCollisionNotAdded] =
            "Another selected item has the same name, and this folder could not be added under a new name. Rename one of them and try again.",
        [MessageCode.TarSourceUnreadable] =
            "A selected item could not be read. It may have been moved or deleted after it was selected.",
        [MessageCode.ListingInconsistent] = "Archive listing is inconsistent.",
        [MessageCode.TooManyEntries] = "This archive has too many entries for Pakko to open. Limit: {0}.",
        [MessageCode.CatalogTooLarge] = "The names in this archive are too long in total for Pakko to open. Limit: {0} characters.",
        [MessageCode.ListingLineTooLong] = "An entry in this archive has a name or details too long for Pakko to open. Limit: {0} bytes.",
        [MessageCode.EntryKeptDamaged] = "'{0}' is damaged; what could be read of it is kept as '{1}': {2}",
        [MessageCode.EntryHeadersDisagree] =
            "Entry '{0}' is damaged: its local header and the central directory disagree on its encryption or compression method, so other programs may read other content from it.",
        [MessageCode.KeepDamagedZipOnly] = "Damaged files are kept only from ZIP archives; a damaged file in this archive leaves nothing.",
        [MessageCode.TarUnreadableNames] =
            "The archive contains file names tar.exe cannot represent on this system (code page {0}), " +
            "so it cannot be read with tar.exe here. Details: {1}",
        [MessageCode.SandboxSetupFailed] = "Sandbox setup failed: {0}",
        [MessageCode.ArchiveInUse] = "The archive is in use by another program: {0}",
        [MessageCode.CannotOpenArchive] = "Cannot open the archive: {0}",
        [MessageCode.CannotReopenArchive] = "Cannot reopen the archive (Win32 error {0}).",

        [MessageCode.HashFolderSkipped] = "Skipped: folder (only supported when a single folder is selected alone)",
        [MessageCode.HashLinkSkipped] = "Skipped: symbolic link or junction (not followed)",
        [MessageCode.HashFileChanged] = "The file changed size while it was being hashed: {0}",

        [MessageCode.NoAntivirusRegistered] = "No antivirus is registered to scan with.",
        [MessageCode.ScanSessionFailed] = "Could not start an antivirus scan session: {0}",
        [MessageCode.ScanCannotReadArchive] = "Could not read archive: {0}",
        [MessageCode.ScanCannotReadEntry] = "Could not read entry: {0}",
        [MessageCode.ScanCannotExtract] = "Could not extract archive for scanning: {0}",
        [MessageCode.ScanRemovedOrBlocked] = "Removed or blocked before Pakko could scan it directly.",
        [MessageCode.ScanEntryFailed] = "The antivirus scan of this entry failed: {0}",
        [MessageCode.ScanEntryBlockedByPolicy] = "An administrator policy blocks this entry's content; the antivirus did not report it clean.",
        [MessageCode.ScanProviderDoesNotReport] = "The registered antivirus did not report known test threats through AMSI, so Pakko cannot confirm a clean result; this archive was not scanned.",
        [MessageCode.ScanEntryIntegrityFailed] =
            "Decrypted content failed its integrity check (wrong password or corrupted entry) and was not reported clean.",
        [MessageCode.ScanEntryPasswordProtected] = "Entry is password-protected and was not scanned.",
        [MessageCode.ScanEntryWrongPassword] = "Entry is password-protected with a different password and was not scanned.",
        [MessageCode.ScanEntryUnsupportedMethod] = "Entry uses an unsupported compression method under encryption and was not scanned.",
        [MessageCode.ScanEntryAuthenticationFailed] = "Entry failed decryption authentication (corrupted or tampered) and was not scanned.",
        [MessageCode.ScanEntryTooLarge] = "Entry is larger than {0} MiB and was not scanned.",

        [MessageCode.SystemInvalidName] = SystemErrorTemplate,
        [MessageCode.SystemAccessDenied] = SystemErrorTemplate,
        [MessageCode.SystemSharingViolation] = SystemErrorTemplate,
        [MessageCode.SystemDiskFull] = SystemErrorTemplate,
        [MessageCode.ContentCrcMismatch] = "Content failed CRC-32 check (expected {0}, got {1}).",
        [MessageCode.ContentLargerThanDeclared] = "Content is larger than its declared size ({0} bytes).",
        [MessageCode.ContentSmallerThanDeclared] = "Content is smaller than its declared size ({0} bytes).",
        [MessageCode.EntryDataTruncated] = "ZIP entry data ends before its declared size.",
        [MessageCode.ContentDamaged] = "The compressed data is damaged.",

        [MessageCode.RecoveryPercentInvalid] = "Recovery data must be between 1 and 100 percent ({0} was given).",
        [MessageCode.RecoveryDataDisabled] = "Recovery data is disabled by Group Policy.",
        [MessageCode.RecoveryDataNotCreated] = "Recovery data was not created: {0}",
        [MessageCode.RecoveryDataFileTooLarge] = "Recovery data was not created: the archive is empty or too large.",
        [MessageCode.RecoveryOldVolumeNotDeleted] = "A recovery file left from an earlier version of the archive could not be deleted: {0}",
        [MessageCode.RecoveryDataDamagedRepairable] = "The archive is damaged (damaged blocks: {0} of {1}); its recovery data can repair it (recovery blocks: {2}).",
        [MessageCode.RecoveryDataDamagedNotRepairable] = "The archive is damaged (damaged blocks: {0} of {1}) beyond what its recovery data can repair (recovery blocks: {2}).",
        [MessageCode.RecoveryDataRepairTooLarge] = "The archive is damaged (damaged blocks: {0} of {1}); repairing this much is beyond what Pakko can do.",
        [MessageCode.RecoveryDataDoesNotMatch] = "The recovery data does not match the archive (differing blocks: {0} of {1}), but the archive itself tests as intact: the recovery data is probably from an earlier version of it.",
        [MessageCode.RecoveryDataUnusable] = "The recovery data is damaged or in a form Pakko cannot read.",
        [MessageCode.RecoveryDataForAnotherFile] = "The recovery data next to the archive was made for another file.",
        [MessageCode.RecoveryDataTargetNotFound] = "The file this recovery data protects was not found next to it.",
        [MessageCode.RecoveryDataNameMismatch] = "The recovery data was made for a file with another name; it matches this archive by its content.",
        [MessageCode.RecoveryDataNotFound] = "No recovery data was found next to the archive.",
        [MessageCode.RecoveryDataRepaired] = "The archive was repaired (repaired blocks: {0} of {1}). The repaired copy is {2}; the original was not changed.",
        [MessageCode.RecoveryRepairCheckFailed] = "The repaired copy did not match the recovery data and was not kept.",
        [MessageCode.RecoveryRepairNotWritten] = "The repaired copy could not be written: {0}",
        [MessageCode.RecoveryDataIntact] = "The archive matches its recovery data (blocks: {0}, recovery blocks: {1}).",
    };

    /// <summary>Every code with a template — all of <see cref="MessageCode"/> except <see cref="MessageCode.None"/>.</summary>
    public static IEnumerable<MessageCode> Codes => Templates.Keys.Where(code => code != MessageCode.None);

    /// <summary>The English template for <paramref name="code"/>.</summary>
    public static string English(MessageCode code) =>
        Templates.TryGetValue(code, out string? template) ? template : Templates[MessageCode.None];
}
