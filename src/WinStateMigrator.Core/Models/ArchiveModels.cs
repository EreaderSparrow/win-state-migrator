namespace WinStateMigrator.Core.Models;

public enum ArchiveOutputFormat
{
    SevenZip,
    Zip,
    TarZst,
    TarGz,
    TarXz,
    TarBz2,
    Tar
}

public enum ArchiveCompressionLevel
{
    Store,
    Fast,
    Normal,
    High,
    Ultra
}

public enum ArchiveCompressionMethodOption
{
    Auto,
    Lzma2,
    Lzma,
    Ppmd,
    BZip2,
    Deflate,
    Deflate64,
    Copy
}

public enum ArchiveZipEncryptionOption
{
    Aes256,
    Aes192,
    Aes128,
    ZipCrypto
}

public enum ArchiveExtractionMode
{
    MergeIntoSingleFolder,
    SubfolderPerArchive
}

public sealed record ArchiveVolumeGroup(
    string AnchorPath,
    IReadOnlyList<string> AllVolumePaths,
    string SuggestedSubfolderName,
    bool IsMultiVolume,
    IReadOnlyList<string> MissingParts);

public sealed record ArchiveEntryInfo(
    int Index,
    string InternalPath,
    string Name,
    bool IsDirectory,
    long UncompressedSize,
    long PackedSize,
    DateTimeOffset LastWriteUtc,
    bool IsEncrypted,
    uint Crc);

public sealed record ArchiveCreateOptions(
    string OutputPath,
    ArchiveOutputFormat Format,
    ArchiveCompressionLevel Level = ArchiveCompressionLevel.Normal,
    long SplitVolumeBytes = 0,
    string? Password = null,
    bool EncryptHeaders = false,
    bool SolidMode = true,
    int ThreadCount = 0,
    ArchiveCompressionMethodOption Method = ArchiveCompressionMethodOption.Auto,
    ArchiveZipEncryptionOption ZipEncryption = ArchiveZipEncryptionOption.Aes256,
    int DictionarySizeMb = 0,
    bool VerifyAfterCreate = false,
    bool DeleteSourcesAfterSuccess = false);

public sealed record ArchiveTestResult(
    string ArchivePath,
    bool Passed,
    int EntryCount,
    long TotalUncompressedBytes,
    string Message);

public sealed record ArchiveBatchResult(
    int ArchivesProcessed,
    int EntriesProcessed,
    int SkippedCount,
    int FailedCount,
    long TotalBytes,
    IReadOnlyList<string> CreatedPaths,
    IReadOnlyList<string> Errors,
    bool PasswordRequired = false,
    bool VerifiedIntact = false);
