using System.Diagnostics;
using WinStateMigrator.Core.Services;
using Xunit;

namespace WinStateMigrator.Core.Tests;

public sealed class FileExplorerCrudTests : IDisposable
{
    private readonly string _tempRoot;

    public FileExplorerCrudTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"wsm_filecrud_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task ListDirectory_RespectsShowHiddenAndPopulatesAttributeFlags()
    {
        var dir = Path.Combine(_tempRoot, "list_attrs");
        Directory.CreateDirectory(dir);

        var visibleFile = Path.Combine(dir, "visible.txt");
        var hiddenFile = Path.Combine(dir, "secret.txt");
        var systemFile = Path.Combine(dir, "sys.dat");
        var dotFile = Path.Combine(dir, ".env");
        var readOnlyFile = Path.Combine(dir, "readonly.txt");
        var hiddenDir = Path.Combine(dir, "HiddenFolder");

        await File.WriteAllTextAsync(visibleFile, "public");
        await File.WriteAllTextAsync(hiddenFile, "hidden");
        await File.WriteAllTextAsync(systemFile, "system");
        await File.WriteAllTextAsync(dotFile, "PORT=8080");
        await File.WriteAllTextAsync(readOnlyFile, "locked");
        Directory.CreateDirectory(hiddenDir);

        File.SetAttributes(hiddenFile, FileAttributes.Hidden);
        File.SetAttributes(systemFile, FileAttributes.System | FileAttributes.Hidden);
        File.SetAttributes(readOnlyFile, FileAttributes.ReadOnly);
        File.SetAttributes(hiddenDir, FileAttributes.Directory | FileAttributes.Hidden);

        var visibleOnly = FileInspectorService.ListDirectory(dir, showHidden: false);
        Assert.Contains(visibleOnly, e => e.Name == "visible.txt" && !e.IsHidden && !e.IsSystem && !e.IsReadOnly);
        Assert.Contains(visibleOnly, e => e.Name == "readonly.txt" && e.IsReadOnly && (e.Attributes & FileAttributes.ReadOnly) != 0);
        Assert.DoesNotContain(visibleOnly, e => e.Name == "secret.txt");
        Assert.DoesNotContain(visibleOnly, e => e.Name == "sys.dat");
        Assert.DoesNotContain(visibleOnly, e => e.Name == ".env");
        Assert.DoesNotContain(visibleOnly, e => e.Name == "HiddenFolder/");

        var withHidden = FileInspectorService.ListDirectory(dir, showHidden: true);
        var secretEntry = Assert.Single(withHidden, e => e.Name == "secret.txt");
        Assert.True(secretEntry.IsHidden);
        Assert.False(secretEntry.IsSystem);
        Assert.True((secretEntry.Attributes & FileAttributes.Hidden) != 0);

        var sysEntry = Assert.Single(withHidden, e => e.Name == "sys.dat");
        Assert.True(sysEntry.IsHidden);
        Assert.True(sysEntry.IsSystem);
        Assert.True((sysEntry.Attributes & FileAttributes.System) != 0);

        var dotEntry = Assert.Single(withHidden, e => e.Name == ".env");
        Assert.True(dotEntry.IsHidden);
        Assert.False(dotEntry.IsSystem);

        var hiddenDirEntry = Assert.Single(withHidden, e => e.Name == "HiddenFolder/");
        Assert.True(hiddenDirEntry.IsDirectory);
        Assert.True(hiddenDirEntry.IsHidden);
    }

    [Theory]
    [InlineData("CON", false)]
    [InlineData("NUL.txt", false)]
    [InlineData("COM1", false)]
    [InlineData("LPT9.log", false)]
    [InlineData("trailingdot.", false)]
    [InlineData("trailingspace ", false)]
    [InlineData("..", false)]
    [InlineData(".", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("bad/slash", false)]
    [InlineData(@"bad\backslash", false)]
    [InlineData("bad:colon", false)]
    [InlineData("bad*star", false)]
    [InlineData("bad?question", false)]
    [InlineData("bad\"quote", false)]
    [InlineData("bad<lt", false)]
    [InlineData("bad>gt", false)]
    [InlineData("bad|pipe", false)]
    [InlineData("config.json", true)]
    [InlineData(".env", true)]
    [InlineData("My Save (2).tar.gz", true)]
    [InlineData("日本語ファイル.txt", true)]
    [InlineData("résumé_2026.md", true)]
    public void IsValidFileName_ValidatesReservedNamesCharsAndUnicode(string candidate, bool expectedValid)
    {
        var ok = FileManagementService.IsValidFileName(candidate, out var errorReason);
        Assert.Equal(expectedValid, ok);
        Assert.Equal(expectedValid, FileManagementService.IsValidFileName(candidate));

        if (expectedValid)
        {
            Assert.Null(errorReason);
        }
        else
        {
            Assert.False(string.IsNullOrWhiteSpace(errorReason));
        }
    }

    [Fact]
    public void CreateNewFolderAndFile_AutoIncrementsCollisionNumbering()
    {
        var dir = Path.Combine(_tempRoot, "create_collisions");
        Directory.CreateDirectory(dir);

        var folder1 = FileManagementService.CreateNewFolder(dir);
        var folder2 = FileManagementService.CreateNewFolder(dir);
        var folder3 = FileManagementService.CreateNewFolder(dir);

        Assert.Equal("New folder", Path.GetFileName(folder1));
        Assert.Equal("New folder (2)", Path.GetFileName(folder2));
        Assert.Equal("New folder (3)", Path.GetFileName(folder3));
        Assert.True(Directory.Exists(folder1));
        Assert.True(Directory.Exists(folder2));
        Assert.True(Directory.Exists(folder3));

        var file1 = FileManagementService.CreateNewFile(dir);
        var file2 = FileManagementService.CreateNewFile(dir);
        var dotFile1 = FileManagementService.CreateNewFile(dir, ".gitignore");
        var dotFile2 = FileManagementService.CreateNewFile(dir, ".gitignore");

        Assert.Equal("New Text Document.txt", Path.GetFileName(file1));
        Assert.Equal("New Text Document (2).txt", Path.GetFileName(file2));
        Assert.Equal(".gitignore", Path.GetFileName(dotFile1));
        Assert.Equal(".gitignore (2)", Path.GetFileName(dotFile2));
        Assert.True(File.Exists(file1));
        Assert.True(File.Exists(file2));
        Assert.True(File.Exists(dotFile1));
        Assert.True(File.Exists(dotFile2));
    }

    [Fact]
    public async Task RenameEntry_SupportsStandardAndCaseOnlyNtfsRename()
    {
        var dir = Path.Combine(_tempRoot, "rename_tests");
        Directory.CreateDirectory(dir);

        var filePath = Path.Combine(dir, "oldname.txt");
        await File.WriteAllTextAsync(filePath, "hello");
        var renamedFile = FileManagementService.RenameEntry(filePath, "renamed.txt");
        Assert.Equal("renamed.txt", Path.GetFileName(renamedFile));
        Assert.True(File.Exists(renamedFile));

        var folderPath = Path.Combine(dir, "old_folder");
        Directory.CreateDirectory(folderPath);
        var renamedFolder = FileManagementService.RenameEntry(folderPath, "new_folder");
        Assert.Equal("new_folder", Path.GetFileName(renamedFolder));
        Assert.True(Directory.Exists(renamedFolder));

        // Case-only NTFS rename on file
        var lowerFile = Path.Combine(dir, "myconfig.json");
        await File.WriteAllTextAsync(lowerFile, "{\"v\":1}");
        var casedFile = FileManagementService.RenameEntry(lowerFile, "MyConfig.JSON");
        Assert.Equal(Path.Combine(dir, "MyConfig.JSON"), casedFile);

        // Case-only NTFS rename on directory
        var lowerDir = Path.Combine(dir, "subfolder");
        Directory.CreateDirectory(lowerDir);
        await File.WriteAllTextAsync(Path.Combine(lowerDir, "inner.txt"), "inside");
        var casedDir = FileManagementService.RenameEntry(lowerDir, "SubFolder");
        Assert.Equal(Path.Combine(dir, "SubFolder"), casedDir);

        var onDiskNames = new DirectoryInfo(dir)
            .GetFileSystemInfos()
            .Select(i => i.Name)
            .ToList();

        Assert.Contains("MyConfig.JSON", onDiskNames, StringComparer.Ordinal);
        Assert.DoesNotContain("myconfig.json", onDiskNames, StringComparer.Ordinal);
        Assert.Contains("SubFolder", onDiskNames, StringComparer.Ordinal);
        Assert.DoesNotContain("subfolder", onDiskNames, StringComparer.Ordinal);
        Assert.Equal("inside", await File.ReadAllTextAsync(Path.Combine(casedDir, "inner.txt")));

        // Renaming onto an already-existing sibling fails cleanly
        Assert.Throws<IOException>(() => FileManagementService.RenameEntry(renamedFile, "MyConfig.JSON"));
        Assert.Throws<ArgumentException>(() => FileManagementService.RenameEntry(renamedFile, "CON"));
    }

    [Fact]
    public async Task DuplicateEntriesAsync_DuplicatesFilesAndNestedFoldersWithCopySuffix()
    {
        var dir = Path.Combine(_tempRoot, "duplicate_tests");
        Directory.CreateDirectory(dir);

        var notes = Path.Combine(dir, "notes.txt");
        await File.WriteAllTextAsync(notes, "note-body");

        var assets = Path.Combine(dir, "assets");
        var nested = Path.Combine(assets, "sub");
        Directory.CreateDirectory(nested);
        await File.WriteAllBytesAsync(Path.Combine(nested, "icon.bin"), [1, 2, 3, 4, 5]);

        var firstDup = await FileManagementService.DuplicateEntriesAsync([notes, assets]);
        Assert.Equal(2, firstDup.SucceededCount);
        Assert.Equal(0, firstDup.FailedCount);
        Assert.Contains(Path.Combine(dir, "notes - Copy.txt"), firstDup.CreatedOrUpdatedPaths);
        Assert.Contains(Path.Combine(dir, "assets - Copy"), firstDup.CreatedOrUpdatedPaths);
        Assert.Equal("note-body", await File.ReadAllTextAsync(Path.Combine(dir, "notes - Copy.txt")));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, await File.ReadAllBytesAsync(Path.Combine(dir, "assets - Copy", "sub", "icon.bin")));

        var secondDup = await FileManagementService.DuplicateEntriesAsync([notes, assets]);
        Assert.Equal(2, secondDup.SucceededCount);
        Assert.Equal(0, secondDup.FailedCount);
        Assert.Contains(Path.Combine(dir, "notes - Copy (2).txt"), secondDup.CreatedOrUpdatedPaths);
        Assert.Contains(Path.Combine(dir, "assets - Copy (2)"), secondDup.CreatedOrUpdatedPaths);
    }

    [Fact]
    public async Task CopyOrMoveEntriesAsync_HandlesRecursiveCopyMoveSameFolderPasteAndCycleGuard()
    {
        var workspace = Path.Combine(_tempRoot, "copy_move");
        var srcRoot = Path.Combine(workspace, "src");
        var destRoot = Path.Combine(workspace, "dest");
        var nested = Path.Combine(srcRoot, "tree", "deep");
        Directory.CreateDirectory(nested);
        Directory.CreateDirectory(destRoot);

        var treeDir = Path.Combine(srcRoot, "tree");
        var payloadFile = Path.Combine(nested, "data.bin");
        var payloadBytes = new byte[2048];
        Random.Shared.NextBytes(payloadBytes);
        await File.WriteAllBytesAsync(payloadFile, payloadBytes);

        // 1. Recursive Copy
        var copyResult = await FileManagementService.CopyOrMoveEntriesAsync(
            [treeDir],
            destRoot,
            isMove: false,
            collision: FileCollisionBehavior.AutoRename);

        Assert.Equal(1, copyResult.SucceededCount);
        Assert.Equal(0, copyResult.FailedCount);
        Assert.True(Directory.Exists(treeDir));
        Assert.Equal(payloadBytes, await File.ReadAllBytesAsync(Path.Combine(destRoot, "tree", "deep", "data.bin")));

        // 2. Same-folder auto-rename paste
        var sameFolderPaste = await FileManagementService.CopyOrMoveEntriesAsync(
            [treeDir],
            srcRoot,
            isMove: false,
            collision: FileCollisionBehavior.AutoRename);

        Assert.Equal(1, sameFolderPaste.SucceededCount);
        Assert.Equal(0, sameFolderPaste.FailedCount);
        Assert.True(Directory.Exists(Path.Combine(srcRoot, "tree - Copy", "deep")));
        Assert.Equal(payloadBytes, await File.ReadAllBytesAsync(Path.Combine(srcRoot, "tree - Copy", "deep", "data.bin")));

        // 3. Cycle guard: copy/move folder into itself or descendant must be rejected
        var copyCycleSelf = await FileManagementService.CopyOrMoveEntriesAsync([treeDir], treeDir, isMove: false);
        Assert.Equal(0, copyCycleSelf.SucceededCount);
        Assert.Equal(1, copyCycleSelf.FailedCount);
        Assert.Contains(copyCycleSelf.Errors, e => e.Contains("into itself or a subfolder", StringComparison.OrdinalIgnoreCase));

        var moveCycleDescendant = await FileManagementService.CopyOrMoveEntriesAsync([treeDir], nested, isMove: true);
        Assert.Equal(0, moveCycleDescendant.SucceededCount);
        Assert.Equal(1, moveCycleDescendant.FailedCount);
        Assert.Contains(moveCycleDescendant.Errors, e => e.Contains("into itself or a subfolder", StringComparison.OrdinalIgnoreCase));

        // 4. Recursive Move to a separate folder
        var moveDest = Path.Combine(workspace, "moved");
        Directory.CreateDirectory(moveDest);
        var moveResult = await FileManagementService.CopyOrMoveEntriesAsync([treeDir], moveDest, isMove: true);
        Assert.Equal(1, moveResult.SucceededCount);
        Assert.Equal(0, moveResult.FailedCount);
        Assert.False(Directory.Exists(treeDir));
        Assert.Equal(payloadBytes, await File.ReadAllBytesAsync(Path.Combine(moveDest, "tree", "deep", "data.bin")));
    }

    [Fact]
    public async Task GetDetailedPropertiesAsync_And_SetEntryAttributes_ReportSizesCountsAndToggleFlags()
    {
        var root = Path.Combine(_tempRoot, "props_test");
        var sub = Path.Combine(root, "sub");
        Directory.CreateDirectory(sub);

        var f1 = Path.Combine(root, "a.bin");
        var f2 = Path.Combine(sub, "b.bin");
        await File.WriteAllBytesAsync(f1, new byte[100]);
        await File.WriteAllBytesAsync(f2, new byte[5000]);

        var dirProps = await FileManagementService.GetDetailedPropertiesAsync([root]);
        Assert.True(dirProps.IsDirectory);
        Assert.Equal(2, dirProps.FileCount);
        Assert.Equal(1, dirProps.DirectoryCount);
        Assert.Equal(5100, dirProps.LogicalSizeBytes);
        Assert.True(dirProps.SizeOnDiskBytes >= dirProps.LogicalSizeBytes);

        var fileProps = await FileManagementService.GetDetailedPropertiesAsync([f1]);
        Assert.False(fileProps.IsDirectory);
        Assert.Equal(1, fileProps.FileCount);
        Assert.Equal(100, fileProps.LogicalSizeBytes);
        Assert.True(fileProps.SizeOnDiskBytes > 0);
        Assert.False(fileProps.IsReadOnly);
        Assert.False(fileProps.IsHidden);

        FileManagementService.SetEntryAttributes(f1, isReadOnly: true, isHidden: true);
        var updatedProps = await FileManagementService.GetDetailedPropertiesAsync([f1]);
        Assert.True(updatedProps.IsReadOnly);
        Assert.True(updatedProps.IsHidden);

        FileManagementService.SetEntryAttributes(f1, isReadOnly: false, isHidden: false);
        var clearedProps = await FileManagementService.GetDetailedPropertiesAsync([f1]);
        Assert.False(clearedProps.IsReadOnly);
        Assert.False(clearedProps.IsHidden);
    }

    [Fact]
    public async Task CompressAndExtractArchiveAsync_RoundTripsZipAndSevenZipWithNestedContents()
    {
        var srcDir = Path.Combine(_tempRoot, "archive_src");
        var nestedDir = Path.Combine(srcDir, "nested", "inner");
        var emptyDir = Path.Combine(srcDir, "empty_sub");
        Directory.CreateDirectory(nestedDir);
        Directory.CreateDirectory(emptyDir);

        var rootFile = Path.Combine(srcDir, "manifest.json");
        var nestedFile = Path.Combine(nestedDir, "save.dat");
        await File.WriteAllTextAsync(rootFile, "{\"app\":\"WinStateMigrator\"}");
        var binaryPayload = Enumerable.Range(0, 512).Select(i => (byte)(i & 0xFF)).ToArray();
        await File.WriteAllBytesAsync(nestedFile, binaryPayload);

        // 1. ZIP round-trip
        var zipPath = Path.Combine(_tempRoot, "bundle.zip");
        var zipCompress = await FileManagementService.CompressEntriesAsync([srcDir], zipPath, ArchiveFormat.Zip);
        Assert.Equal(1, zipCompress.SucceededCount);
        Assert.Equal(0, zipCompress.FailedCount);
        Assert.True(File.Exists(zipPath));

        var zipExtractDir = Path.Combine(_tempRoot, "extract_zip");
        var zipExtract = await FileManagementService.ExtractArchiveAsync(zipPath, zipExtractDir);
        Assert.True(zipExtract.SucceededCount > 0);
        Assert.Equal(0, zipExtract.FailedCount);
        Assert.Equal("{\"app\":\"WinStateMigrator\"}", await File.ReadAllTextAsync(Path.Combine(zipExtractDir, "archive_src", "manifest.json")));
        Assert.Equal(binaryPayload, await File.ReadAllBytesAsync(Path.Combine(zipExtractDir, "archive_src", "nested", "inner", "save.dat")));
        Assert.True(Directory.Exists(Path.Combine(zipExtractDir, "archive_src", "empty_sub")));

        // 2. 7z round-trip (Windows 11 tar.exe --format=7zip or 7z.exe)
        var sevenZipPath = Path.Combine(_tempRoot, "bundle.7z");
        var sevenZipCompress = await FileManagementService.CompressEntriesAsync([srcDir], sevenZipPath, ArchiveFormat.SevenZip);
        Assert.Equal(1, sevenZipCompress.SucceededCount);
        Assert.Equal(0, sevenZipCompress.FailedCount);
        Assert.True(File.Exists(sevenZipPath));

        var sevenZipExtractDir = Path.Combine(_tempRoot, "extract_7z");
        var sevenZipExtract = await FileManagementService.ExtractArchiveAsync(sevenZipPath, sevenZipExtractDir);
        Assert.True(sevenZipExtract.SucceededCount > 0);
        Assert.Equal(0, sevenZipExtract.FailedCount);
        Assert.Equal("{\"app\":\"WinStateMigrator\"}", await File.ReadAllTextAsync(Path.Combine(sevenZipExtractDir, "archive_src", "manifest.json")));
        Assert.Equal(binaryPayload, await File.ReadAllBytesAsync(Path.Combine(sevenZipExtractDir, "archive_src", "nested", "inner", "save.dat")));
    }

    [Fact]
    public async Task DeletePermanentlyAsync_DeletesReadOnlyTreesAndNeverDeletesJunctionTargets()
    {
        // 1. Nested read-only files & directory
        var readOnlyTree = Path.Combine(_tempRoot, "ro_tree");
        var readOnlySub = Path.Combine(readOnlyTree, ".git", "objects");
        Directory.CreateDirectory(readOnlySub);
        var roFile = Path.Combine(readOnlySub, "pack.idx");
        await File.WriteAllTextAsync(roFile, "readonly-git-object");
        File.SetAttributes(roFile, FileAttributes.ReadOnly);
        File.SetAttributes(readOnlySub, FileAttributes.Directory | FileAttributes.ReadOnly);

        var delTreeResult = await FileManagementService.DeletePermanentlyAsync([readOnlyTree]);
        Assert.Equal(1, delTreeResult.SucceededCount);
        Assert.Equal(0, delTreeResult.FailedCount);
        Assert.False(Directory.Exists(readOnlyTree));

        // 2. Directory junction safety: deleting a junction (directly or via parent) must NEVER delete target contents
        var targetDir = Path.Combine(_tempRoot, "junction_target");
        Directory.CreateDirectory(targetDir);
        var targetFile = Path.Combine(targetDir, "keep_me.txt");
        await File.WriteAllTextAsync(targetFile, "precious-data");

        var directJunction = Path.Combine(_tempRoot, "direct_junction");
        Assert.True(TryCreateDirectoryJunction(directJunction, targetDir));
        Assert.True((File.GetAttributes(directJunction) & FileAttributes.ReparsePoint) != 0);

        var delDirect = await FileManagementService.DeletePermanentlyAsync([directJunction]);
        Assert.Equal(1, delDirect.SucceededCount);
        Assert.Equal(0, delDirect.FailedCount);
        Assert.False(Directory.Exists(directJunction));
        Assert.True(File.Exists(targetFile));
        Assert.Equal("precious-data", await File.ReadAllTextAsync(targetFile));

        var containerDir = Path.Combine(_tempRoot, "container_with_junction");
        Directory.CreateDirectory(containerDir);
        var nestedJunction = Path.Combine(containerDir, "linked_sub");
        Assert.True(TryCreateDirectoryJunction(nestedJunction, targetDir));

        var delContainer = await FileManagementService.DeletePermanentlyAsync([containerDir]);
        Assert.Equal(1, delContainer.SucceededCount);
        Assert.Equal(0, delContainer.FailedCount);
        Assert.False(Directory.Exists(containerDir));
        Assert.True(File.Exists(targetFile));
        Assert.Equal("precious-data", await File.ReadAllTextAsync(targetFile));
    }

    [Fact]
    public async Task DeleteToRecycleBin_DeletesFakeTextFileAndNestedFolderCleanly()
    {
        var dir = Path.Combine(_tempRoot, "recycle_bin_verify");
        Directory.CreateDirectory(dir);

        var fakeTxt = Path.Combine(dir, "waom_fake_verify.txt");
        await File.WriteAllTextAsync(fakeTxt, "WAOM delete verification payload");

        var fakeFolder = Path.Combine(dir, "waom_fake_folder");
        var nestedDir = Path.Combine(fakeFolder, "sub");
        Directory.CreateDirectory(nestedDir);
        await File.WriteAllTextAsync(Path.Combine(fakeFolder, "root_note.txt"), "root-payload");
        await File.WriteAllTextAsync(Path.Combine(nestedDir, "nested_note.txt"), "nested-payload");

        var result = FileManagementService.DeleteToRecycleBin([fakeTxt, fakeFolder]);

        Assert.Equal(2, result.SucceededCount);
        Assert.Equal(0, result.FailedCount);
        Assert.Empty(result.Errors);
        Assert.False(File.Exists(fakeTxt));
        Assert.False(Directory.Exists(fakeFolder));
    }

    [Fact]
    public async Task TryDeleteViaSHFileOperationDirect_DeletesFakeTextFileWithZero0x7CError()
    {
        var dir = Path.Combine(_tempRoot, "shfileop_direct");
        Directory.CreateDirectory(dir);

        var fakeTxt = Path.Combine(dir, "direct_sh_verify.txt");
        await File.WriteAllTextAsync(fakeTxt, "Direct SHFileOperationW verification payload");

        var fakeFolder = Path.Combine(dir, "direct_sh_folder");
        Directory.CreateDirectory(fakeFolder);
        await File.WriteAllTextAsync(Path.Combine(fakeFolder, "inside.txt"), "inside-payload");

        var folderWithTrailingSlash = fakeFolder + Path.DirectorySeparatorChar;
        var error = FileManagementService.TryDeleteViaSHFileOperationDirect([fakeTxt, folderWithTrailingSlash]);

        Assert.Null(error);
        Assert.False(File.Exists(fakeTxt));
        Assert.False(Directory.Exists(fakeFolder));
    }

    [Fact]
    public async Task DetectLockingProcesses_And_FindCandidateDiskImages_IdentifyLockedFilesAccurately()
    {
        var dir = Path.Combine(_tempRoot, "lock_detection");
        var isoFolder = Path.Combine(dir, "game_release");
        var unlockedDir = Path.Combine(dir, "unlocked_release");
        Directory.CreateDirectory(isoFolder);
        Directory.CreateDirectory(unlockedDir);

        var lockedTxt = Path.Combine(dir, "held_open.txt");
        await File.WriteAllTextAsync(lockedTxt, "locked-text-payload");

        var lockedIso = Path.Combine(isoFolder, "Tokyo Xtreme Racer.iso");
        await File.WriteAllBytesAsync(lockedIso, [0x43, 0x44, 0x30, 0x30, 0x31]);

        var unlockedIso = Path.Combine(unlockedDir, "clean_unmounted.iso");
        await File.WriteAllBytesAsync(unlockedIso, [0x43, 0x44, 0x30, 0x30, 0x31]);

        using (var txtLock = new FileStream(lockedTxt, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var isoLock = new FileStream(lockedIso, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var foundIsos = FileManagementService.FindCandidateDiskImages([dir]);
            var singleIso = Assert.Single(foundIsos);
            Assert.Equal(Path.GetFullPath(lockedIso), Path.GetFullPath(singleIso), ignoreCase: true);
            Assert.DoesNotContain(foundIsos, p => p.Equals(unlockedIso, StringComparison.OrdinalIgnoreCase));

            var lockingProcs = FileManagementService.DetectLockingProcesses([lockedTxt, isoFolder]);
            Assert.NotNull(lockingProcs);
            foreach (var proc in lockingProcs)
            {
                Assert.True(proc.ProcessId > 0);
                Assert.False(string.IsNullOrWhiteSpace(proc.ApplicationName));
            }

            var lockedDelete = FileManagementService.DeleteToRecycleBin([lockedTxt, isoFolder]);
            Assert.Equal(0, lockedDelete.SucceededCount);
            Assert.Equal(2, lockedDelete.FailedCount);
            Assert.Equal(2, lockedDelete.Errors.Count);
            Assert.All(lockedDelete.Errors, err =>
            {
                Assert.DoesNotContain("system call level is not correct", err, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("0x7C", err, StringComparison.OrdinalIgnoreCase);
            });
            Assert.Contains(lockedDelete.Errors, err =>
                err.Contains("Locked by mounted disk image", StringComparison.OrdinalIgnoreCase) &&
                err.Contains("Tokyo Xtreme Racer.iso", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(lockedDelete.Errors, err =>
                err.Contains("held_open.txt", StringComparison.OrdinalIgnoreCase) &&
                (err.Contains("in use", StringComparison.OrdinalIgnoreCase) ||
                 err.Contains("locked", StringComparison.OrdinalIgnoreCase)));
            Assert.True(File.Exists(lockedTxt));
            Assert.True(Directory.Exists(isoFolder));
        }

        // After releasing file handles, Recycle Bin deletion succeeds cleanly
        var afterRelease = FileManagementService.DeleteToRecycleBin([lockedTxt, isoFolder]);
        Assert.Equal(2, afterRelease.SucceededCount);
        Assert.Equal(0, afterRelease.FailedCount);
        Assert.Empty(afterRelease.Errors);
        Assert.False(File.Exists(lockedTxt));
        Assert.False(Directory.Exists(isoFolder));
    }

    [Theory]
    [InlineData(0x78, "DE_ACCESSDENIEDSRC")]
    [InlineData(0x79, "DE_PATHTOODEEP")]
    [InlineData(0x7C, "DE_INVALIDFILES")]
    [InlineData(0x80, "DE_FILEDESTISFLD")]
    [InlineData(0x85, "DE_FILE_TOO_LARGE")]
    [InlineData(0x402, "0x402")]
    [InlineData(0x10000, "ERRORONDEST")]
    public void FormatShellFileOpError_MapsShellCodesWithoutBogusWin32Translation(int code, string expectedToken)
    {
        var formatted = FileManagementService.FormatShellFileOpError(code);
        Assert.Contains(expectedToken, formatted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("system call level is not correct", formatted, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryCreateDirectoryJunction(string junctionPath, string targetPath)
    {
        using var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        });
        if (proc is null)
        {
            return false;
        }

        proc.WaitForExit(5000);
        return proc.ExitCode == 0 && Directory.Exists(junctionPath);
    }

    private static void ClearReadOnlyRecursive(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                }
            }
            catch { }
        }

        foreach (var dir in Directory.EnumerateDirectories(path, "*", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var attrs = File.GetAttributes(dir);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    Directory.Delete(dir, recursive: false);
                    continue;
                }

                ClearReadOnlyRecursive(dir);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(dir, attrs & ~FileAttributes.ReadOnly);
                }
            }
            catch { }
        }
    }

    public void Dispose()
    {
        try
        {
            ClearReadOnlyRecursive(_tempRoot);
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch { }
    }
}
