namespace Archiver.Core.Models;

/// <summary>
/// What a user-visible Core message says (T-F209). Core fills the English text itself; a frontend
/// renders the code in the user's language. <see cref="None"/> is text Core did not write (an
/// operating-system or .NET exception message, tar.exe's own output), shown as is.
/// </summary>
public enum MessageCode
{
    None = 0,

    // Sources being archived
    SourceNotFound,
    NothingToArchive,
    CannotAccessFile,
    AccessDenied,
    LinkNotArchived,
    FolderLinkNotFollowed,
    ReparsePointNotArchived,
    ArchiveAlreadyExists,
    CannotCreateArchive,
    AccessDeniedCreatingArchive,
    UnexpectedError,
    UnknownArchivingError,
    EntryNameTooLong,
    PasswordNotEntered,
    PasswordEmpty,
    PasswordUnsupportedCharacters,
    PasswordTooLong,
    PasswordOnlyForZip,
    SevenZipEncryptionNotSupported,
    CreationFormatBlocked,
    TarCreationDisabled,
    TarCreationFailed,
    SevenZipWriterUnavailable,
    TarNameNotRepresentable,
    TarSignatureInvalid,
    TarSignatureVerificationFailed,

    // Archives being extracted, tested or listed
    NotAnArchiveExtract,
    NotAnArchiveTest,
    NotAnArchiveList,
    UnsupportedByZipEngine,
    FormatBlocked,
    TarExtractionDisabled,
    FormatNeedsNewerTar,
    FormatNotSupportedByTar,
    ArchiveFormatNotSupportedByTar,
    PasswordProtectedExtract,
    PasswordProtectedTest,
    RememberedPasswordDoesNotFit,
    PasswordProtectedBrowse,
    ZipCorrupted,
    CannotExtractArchive,
    AccessDeniedExtractingArchive,
    CannotReadArchive,
    EntryNameCollision,
    EntryFailed,
    EntryWrongPassword,
    EntryAuthenticationFailed,
    EntryUnsupportedEncryptedMethod,
    InsufficientDiskSpace,
    ZipBombDeclined,
    TarBombDeclined,
    DestinationFileLocked,
    AllEntriesSkipped,
    UnsafeEntryPath,
    EntryAlternateDataStream,
    EntryReservedName,
    EntryControlCharacters,
    CannotExtractEntry,
    EntryThroughReparsePoint,
    FileExistsAtDestination,
    TarExtractionFailed,
    TarUnsafeEntryPath,
    TarListingInconsistent,
    TarSpecialEntry,
    TarDuplicateCopiesNotExtracted,
    TarSourceNameCollisionNotAdded,
    TarSourceUnreadable,
    ListingInconsistent,
    TarUnreadableNames,
    SandboxSetupFailed,
    ArchiveInUse,
    CannotOpenArchive,
    CannotReopenArchive,

    // Hashing
    HashFolderSkipped,
    HashLinkSkipped,
    HashFileChanged,

    // Threat scan
    NoAntivirusRegistered,
    ScanSessionFailed,
    ScanCannotReadArchive,
    ScanCannotReadEntry,
    ScanCannotExtract,
    ScanRemovedOrBlocked,
    ScanEntryFailed,
    ScanEntryIntegrityFailed,
    ScanEntryPasswordProtected,
    ScanEntryWrongPassword,
    ScanEntryUnsupportedMethod,
    ScanEntryAuthenticationFailed,
    ScanEntryTooLarge,
    LocalHeaderMismatch,

    // Error details (T-F297): the English text Windows or Core wrote, kept in every language
    SystemInvalidName,
    SystemAccessDenied,
    SystemSharingViolation,
    SystemDiskFull,
    ContentCrcMismatch,
    ContentLargerThanDeclared,
    ContentSmallerThanDeclared,
    EntryDataTruncated,
    ContentDamaged,

    // T-F322: an encrypted 7z or RAR - tar.exe cannot decrypt either, so no password helps
    PasswordProtectedFormatNotSupported,

    // T-F275: PAR2 recovery data
    RecoveryPercentInvalid,
    RecoveryDataDisabled,
    RecoveryDataNotCreated,
    RecoveryDataFileTooLarge,
    RecoveryOldVolumeNotDeleted,
    RecoveryDataDamagedRepairable,
    RecoveryDataDamagedNotRepairable,
    RecoveryDataRepairTooLarge,
    RecoveryDataDoesNotMatch,
    RecoveryDataUnusable,
    RecoveryDataForAnotherFile,
    RecoveryDataTargetNotFound,
    RecoveryDataNameMismatch,
    RecoveryDataNotFound,
    RecoveryDataRepaired,
    RecoveryRepairCheckFailed,
    RecoveryRepairNotWritten,
    RecoveryDataIntact,

    // Testing through tar.exe (T-F397)
    TestedStructureOnly,

    // Sources named by part of their path (T-F414)
    SourceNamePartsInvalid,
    SourceNamesOverlap,

    // An archive named as a Windows device (T-F419)
    ArchiveNameReserved,

    // A folder where an extracted file goes (T-F419)
    DestinationIsAFolder,

    // A destination folder name Windows cannot parse, such as " " (T-F419)
    DestinationFolderNameInvalid,

    // gzip, bzip2 or xz asked for a folder or several files (T-F413)
    SingleFileFormatNeedsOneFile,

    // An entry kept because an earlier entry of this run took its path; the same words as
    // FileExistsAtDestination, apart because -aos asked only for that one (T-F415)
    FileWrittenEarlierInThisRun,

    // Two names of one file in one tar-family archive: tar.exe stores the second as a link (T-F392)
    TarHardLinkPair,

    // An administrator policy blocked an entry's content: AMSI's own answer, not a clean scan (T-F446)
    ScanEntryBlockedByPolicy,

    // The only AMSI providers are ones measured to answer Clean for known test threats (T-F448)
    ScanProviderDoesNotReport,

    // tar.exe named no version: missing, not signed by Microsoft, or no answer in time (T-F450)
    TarGaveNoVersion,

    // Fewer files came out of a tar-family archive than its listing holds (T-F462)
    ScanFilesMissing,
    TarFilesMissing,

    // tar.exe's listing cannot name the entries, so a selection or filter is refused (T-F452)
    TarListedNameUntrusted,

    // A path whose name Windows trims ("a.txt ", "d.") opens its twin by that path (T-F509)
    SourceNameTrimmed,

    // An archive with more entries than Pakko holds at once (T-F513)
    TooManyEntries,

    // An archive whose names together are longer than Pakko holds at once (T-F529)
    CatalogTooLarge,

    // One line of tar.exe's listing longer than Pakko reads: a name or an owner too long (T-F549)
    ListingLineTooLong,

    // A damaged ZIP entry kept on request, and the formats that keep nothing (T-F496)
    EntryKeptDamaged,
    KeepDamagedZipOnly,

    // T-F571: a ZIP entry whose two headers disagree on encryption or method
    EntryHeadersDisagree,

    // T-F584: a name with half a surrogate pair, which no archive's UTF-8 can hold
    SourceNameNotUnicode,

    // T-F576 stage C: a .Z or LZMA stream of one file, which Pakko does not open (no checksum)
    SingleStreamWithoutChecksum,

    // T-F603: an archive tested before it is put in place, and the stream that cannot be
    ArchiveFailedItsTest,
    ArchiveTestNeedsAFile,
}
