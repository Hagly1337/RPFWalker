// CodeWalker.AI/Services/RpfWorkspaceService.cs
using CodeWalker.AI.Security;
using CodeWalker.GameFiles;
using CodeWalker.ModernArchiveTools;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.AI.Services
{
    public sealed class OpenArchiveHandle
    {
        public string ArchivePath { get; init; }
        public string Name { get; init; }
        public RpfFile Rpf { get; set; }
        public DateTime OpenedUtc { get; init; } = DateTime.UtcNow;
        public long FileSizeBytes { get; set; }
        public DateTime LastWriteUtc { get; set; }
    }

    public sealed class ArchiveInfoDto
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public long FileSizeBytes { get; set; }
        public uint Version { get; set; }
        public string Encryption { get; set; }
        public bool IsAesEncrypted { get; set; }
        public bool IsWritableEncryption { get; set; }
        public uint EntryCount { get; set; }
        public int FileCount { get; set; }
        public int FolderCount { get; set; }
        public int ResourceCount { get; set; }
        public int BinaryCount { get; set; }
        public int GrandTotalRpfCount { get; set; }
        public int GrandTotalFileCount { get; set; }
        public int GrandTotalFolderCount { get; set; }
        public List<string> NestedArchives { get; set; } = new List<string>();
        public string LastError { get; set; }
    }

    public sealed class ArchiveEntryDto
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public string RelativePath { get; set; }
        public string EntryKind { get; set; } // directory, resource, binary, nested_rpf
        public string Extension { get; set; }
        public long SizeBytes { get; set; }
        public long UncompressedSizeBytes { get; set; }
        public bool IsEncrypted { get; set; }
        public uint? ResourceVersion { get; set; }
        public int? SystemSizeBytes { get; set; }
        public int? GraphicsSizeBytes { get; set; }
        public string OwnerArchivePath { get; set; }
        public int DirectoryChildCount { get; set; }
    }

    public sealed class DirectoryListingDto
    {
        public string ArchivePath { get; set; }
        public string DirectoryPath { get; set; }
        public int TotalDirectories { get; set; }
        public int TotalFiles { get; set; }
        public bool Truncated { get; set; }
        public List<ArchiveEntryDto> Directories { get; set; } = new List<ArchiveEntryDto>();
        public List<ArchiveEntryDto> Files { get; set; } = new List<ArchiveEntryDto>();
    }

    public sealed class ArchiveSearchResultDto
    {
        public string ArchivePath { get; set; }
        public string Query { get; set; }
        public string ExtensionFilter { get; set; }
        public int TotalMatches { get; set; }
        public bool Truncated { get; set; }
        public List<ArchiveEntryDto> Matches { get; set; } = new List<ArchiveEntryDto>();
    }

    public sealed class ArchiveExtractionResultDto
    {
        public string ArchivePath { get; set; }
        public string OutputDirectory { get; set; }
        public int MatchedCount { get; set; }
        public int ExtractedCount { get; set; }
        public long TotalBytesWritten { get; set; }
        public List<string> WrittenFiles { get; set; } = new List<string>();
        public List<string> Errors { get; set; } = new List<string>();
    }

    public sealed class ArchiveComparisonDto
    {
        public string LeftArchivePath { get; set; }
        public string RightArchivePath { get; set; }
        public int LeftEntryCount { get; set; }
        public int RightEntryCount { get; set; }
        public int IdenticalCount { get; set; }
        public List<ArchiveDiffItemDto> AddedInRight { get; set; } = new List<ArchiveDiffItemDto>();
        public List<ArchiveDiffItemDto> RemovedFromLeft { get; set; } = new List<ArchiveDiffItemDto>();
        public List<ArchiveDiffItemDto> Modified { get; set; } = new List<ArchiveDiffItemDto>();
    }

    public sealed class ArchiveDiffItemDto
    {
        public string Path { get; set; }
        public string Kind { get; set; }
        public long? LeftSizeBytes { get; set; }
        public long? RightSizeBytes { get; set; }
        public long SizeDeltaBytes { get; set; }
        public string LeftSha256 { get; set; }
        public string RightSha256 { get; set; }
    }

    public sealed class ArchiveAnalysisDto
    {
        public ArchiveInfoDto Info { get; set; }
        public long TotalLogicalFileBytes { get; set; }
        public long DefragmentedEstimateBytes { get; set; }
        public long ReclaimableBytes { get; set; }
        public Dictionary<string, int> ExtensionCounts { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> ExtensionBytes { get; set; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> CategoryCounts { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> EncryptionCounts { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public List<ArchiveEntryDto> LargestFiles { get; set; } = new List<ArchiveEntryDto>();
        public List<string> Warnings { get; set; } = new List<string>();
    }

    public sealed class ArchiveValidationResultDto
    {
        public string ArchivePath { get; set; }
        public bool IsValid { get; set; }
        public string Encryption { get; set; }
        public int ArchivesScanned { get; set; }
        public int EntriesChecked { get; set; }
        public int PayloadsSampled { get; set; }
        public long SampledBytes { get; set; }
        public List<string> Errors { get; set; } = new List<string>();
        public List<string> Warnings { get; set; } = new List<string>();
    }

    public sealed class BackupMetadataDto
    {
        public string BackupId { get; set; }
        public string SourceArchivePath { get; set; }
        public string BackupFilePath { get; set; }
        public string ManifestPath { get; set; }
        public long SizeBytes { get; set; }
        public string Sha256 { get; set; }
        public DateTime CreatedUtc { get; set; }
        public string Reason { get; set; }
    }

    /// <summary>
    /// Thread-safe, per-archive lock coordinator preventing conflicting concurrent writes to the same archive.
    /// </summary>
    public sealed class ArchiveWriteCoordinator
    {
        private readonly ConcurrentDictionary<string, SemaphoreSlim> locks = new(StringComparer.OrdinalIgnoreCase);

        public async Task<IDisposable> AcquireWriteLockAsync(string archivePath, CancellationToken ct = default)
        {
            var key = Path.GetFullPath(archivePath);
            var sem = locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
            await sem.WaitAsync(ct).ConfigureAwait(false);
            return new Releaser(sem);
        }

        private sealed class Releaser : IDisposable
        {
            private SemaphoreSlim sem;
            public Releaser(SemaphoreSlim sem) => this.sem = sem;
            public void Dispose() => Interlocked.Exchange(ref sem, null)?.Release();
        }
    }

    /// <summary>
    /// Real RPF7 workspace service built directly on CodeWalker.Core.RpfFile.
    /// Handles opening, listing, searching, extracting, comparing, analyzing, validating,
    /// backing up, restoring, and safely mutating archives.
    /// </summary>
    public sealed class RpfWorkspaceService
    {
        private readonly McpSecurityPolicy security;
        private readonly PendingConfirmationManager confirmations;
        private readonly OperationLogService opLog;
        private readonly ArchiveWriteCoordinator writeCoordinator;
        private readonly ConcurrentDictionary<string, OpenArchiveHandle> openArchives = new(StringComparer.OrdinalIgnoreCase);
        private string activeArchivePath;
        private string gtaPath;
        private bool gtaGen9;

        public RpfWorkspaceService(
            McpSecurityPolicy security,
            PendingConfirmationManager confirmations,
            OperationLogService opLog,
            ArchiveWriteCoordinator writeCoordinator = null)
        {
            this.security = security ?? throw new ArgumentNullException(nameof(security));
            this.confirmations = confirmations ?? throw new ArgumentNullException(nameof(confirmations));
            this.opLog = opLog ?? throw new ArgumentNullException(nameof(opLog));
            this.writeCoordinator = writeCoordinator ?? new ArchiveWriteCoordinator();
        }

        public ArchiveWriteCoordinator WriteCoordinator => writeCoordinator;
        public string ActiveArchivePath => activeArchivePath;
        public string GtaPath => gtaPath;
        public bool GtaGen9 => gtaGen9;

        public void ConfigureGtaContext(string path, bool isGen9)
        {
            gtaPath = path;
            gtaGen9 = isGen9;
            RpfKeyInitializer.EnsureLoaded(gtaPath, gtaGen9, out _, out _);
        }

        public IReadOnlyList<string> GetOpenArchivePaths() =>
            openArchives.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

        public IReadOnlyList<ArchiveInfoDto> ListOpenArchives()
        {
            var list = new List<ArchiveInfoDto>();
            foreach (var handle in openArchives.Values.OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(BuildArchiveInfo(handle.Rpf, handle.ArchivePath));
            }
            return list;
        }

        public Task<ArchiveInfoDto> OpenArchiveAsync(string archivePath, CancellationToken ct = default)
        {
            var fullPath = security.ValidateFileSystemPath(archivePath, mustExist: true);
            if (!fullPath.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Target file is not an .rpf archive: " + fullPath);

            return Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                RpfKeyInitializer.EnsureLoaded(gtaPath, gtaGen9, out _, out _);
                var rpf = LoadAndScanRpf(fullPath, ct);
                var fi = new FileInfo(fullPath);
                var handle = new OpenArchiveHandle
                {
                    ArchivePath = fullPath,
                    Name = Path.GetFileName(fullPath),
                    Rpf = rpf,
                    FileSizeBytes = fi.Length,
                    LastWriteUtc = fi.LastWriteTimeUtc
                };
                openArchives[fullPath] = handle;
                activeArchivePath = fullPath;
                return BuildArchiveInfo(rpf, fullPath);
            }, ct);
        }

        public bool CloseArchive(string archivePath)
        {
            if (string.IsNullOrWhiteSpace(archivePath))
            {
                archivePath = activeArchivePath;
            }
            if (string.IsNullOrWhiteSpace(archivePath)) return false;

            var fullPath = Path.GetFullPath(archivePath);
            var removed = openArchives.TryRemove(fullPath, out _);
            if (removed && string.Equals(activeArchivePath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                activeArchivePath = openArchives.Keys.FirstOrDefault();
            }
            return removed;
        }

        public async Task<RpfFile> EnsureArchiveOpenAsync(string archivePath, CancellationToken ct = default)
        {
            var target = string.IsNullOrWhiteSpace(archivePath) ? activeArchivePath : archivePath;
            if (string.IsNullOrWhiteSpace(target))
                throw new InvalidOperationException("No RPF archive is open or specified. Open an archive first with rpf_open_archive.");

            var fullPath = security.ValidateFileSystemPath(target, mustExist: true);
            if (openArchives.TryGetValue(fullPath, out var existing))
            {
                var fi = new FileInfo(fullPath);
                if (fi.Exists && fi.Length == existing.FileSizeBytes && fi.LastWriteTimeUtc == existing.LastWriteUtc)
                {
                    activeArchivePath = fullPath;
                    return existing.Rpf;
                }
            }

            await OpenArchiveAsync(fullPath, ct).ConfigureAwait(false);
            return openArchives[fullPath].Rpf;
        }

        public async Task<ArchiveInfoDto> GetArchiveInfoAsync(string archivePath, CancellationToken ct = default)
        {
            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            return BuildArchiveInfo(rpf, rpf.GetPhysicalFilePath());
        }

        public async Task<DirectoryListingDto> ListDirectoryAsync(string archivePath, string directoryPath = null, bool recursive = false, int maxEntries = 0, CancellationToken ct = default)
        {
            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            var physicalPath = rpf.GetPhysicalFilePath();
            var limit = maxEntries > 0 ? Math.Min(maxEntries, security.MaxEntriesPerListing) : security.MaxEntriesPerListing;

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var dir = ResolveDirectory(rpf, directoryPath);
                if (dir == null)
                    throw new DirectoryNotFoundException("Directory not found in RPF: " + (directoryPath ?? "/"));

                var childMap = BuildChildArchiveMap(rpf);
                var result = new DirectoryListingDto
                {
                    ArchivePath = physicalPath,
                    DirectoryPath = NormalizeRelative(rpf, dir.Path)
                };

                if (!recursive)
                {
                    foreach (var sub in dir.Directories ?? Enumerable.Empty<RpfDirectoryEntry>())
                    {
                        ct.ThrowIfCancellationRequested();
                        result.TotalDirectories++;
                        if (result.Directories.Count < limit)
                            result.Directories.Add(ToEntryDto(rpf, sub, childMap));
                        else
                            result.Truncated = true;
                    }
                    foreach (var file in dir.Files ?? Enumerable.Empty<RpfFileEntry>())
                    {
                        ct.ThrowIfCancellationRequested();
                        result.TotalFiles++;
                        if (result.Files.Count < limit)
                            result.Files.Add(ToEntryDto(rpf, file, childMap));
                        else
                            result.Truncated = true;
                    }
                }
                else
                {
                    var stack = new Stack<RpfDirectoryEntry>();
                    stack.Push(dir);
                    while (stack.Count > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        var cur = stack.Pop();
                        foreach (var sub in cur.Directories ?? Enumerable.Empty<RpfDirectoryEntry>())
                        {
                            result.TotalDirectories++;
                            if (result.Directories.Count < limit)
                                result.Directories.Add(ToEntryDto(rpf, sub, childMap));
                            else
                                result.Truncated = true;
                            stack.Push(sub);
                        }
                        foreach (var file in cur.Files ?? Enumerable.Empty<RpfFileEntry>())
                        {
                            result.TotalFiles++;
                            if (result.Files.Count < limit)
                                result.Files.Add(ToEntryDto(rpf, file, childMap));
                            else
                                result.Truncated = true;

                            if (childMap.TryGetValue(file, out var nested) && nested.Root != null)
                            {
                                stack.Push(nested.Root);
                            }
                        }
                    }
                }

                return result;
            }, ct).ConfigureAwait(false);
        }

        public async Task<ArchiveSearchResultDto> SearchFilesAsync(
            string archivePath,
            string query = null,
            string extension = null,
            string pathFilter = null,
            long? minSize = null,
            long? maxSize = null,
            int maxResults = 250,
            CancellationToken ct = default)
        {
            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            var physicalPath = rpf.GetPhysicalFilePath();
            var limit = Math.Clamp(maxResults <= 0 ? 250 : maxResults, 1, security.MaxSearchResults);
            var normalizedExt = NormalizeExtensionFilter(extension);
            var regex = BuildOptionalWildcardRegex(query);

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var childMap = BuildChildArchiveMap(rpf);
                var result = new ArchiveSearchResultDto
                {
                    ArchivePath = physicalPath,
                    Query = query ?? string.Empty,
                    ExtensionFilter = normalizedExt ?? string.Empty
                };

                foreach (var entry in EnumerateAllFileEntries(rpf))
                {
                    ct.ThrowIfCancellationRequested();
                    var name = entry.Name ?? string.Empty;
                    var path = entry.Path ?? name;
                    var size = entry.GetFileSize();

                    if (normalizedExt != null && !name.EndsWith(normalizedExt, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!string.IsNullOrWhiteSpace(pathFilter) &&
                        path.IndexOf(pathFilter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    if (minSize.HasValue && size < minSize.Value) continue;
                    if (maxSize.HasValue && size > maxSize.Value) continue;

                    if (!string.IsNullOrWhiteSpace(query))
                    {
                        var matched = regex != null
                            ? (regex.IsMatch(name) || regex.IsMatch(path))
                            : (name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                               path.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
                        if (!matched) continue;
                    }

                    result.TotalMatches++;
                    if (result.Matches.Count < limit)
                        result.Matches.Add(ToEntryDto(rpf, entry, childMap));
                    else
                        result.Truncated = true;
                }

                return result;
            }, ct).ConfigureAwait(false);
        }

        public async Task<ArchiveEntryDto> GetEntryInfoAsync(string archivePath, string entryPath, CancellationToken ct = default)
        {
            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            var safeEntry = McpSecurityPolicy.ValidateArchiveEntryPath(entryPath, allowEmpty: false);

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var entry = FindEntry(rpf, safeEntry);
                if (entry == null)
                    throw new FileNotFoundException("RPF entry not found: " + safeEntry);
                return ToEntryDto(rpf, entry, BuildChildArchiveMap(rpf));
            }, ct).ConfigureAwait(false);
        }

        public async Task<(RpfFileEntry Entry, byte[] RawDecompressedBytes, byte[] PackedBytes)> ReadEntryBytesAsync(
            string archivePath,
            string entryPath,
            bool includeResourceHeader = false,
            CancellationToken ct = default)
        {
            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            var safeEntry = McpSecurityPolicy.ValidateArchiveEntryPath(entryPath, allowEmpty: false);

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var entry = FindEntry(rpf, safeEntry) as RpfFileEntry
                    ?? throw new FileNotFoundException("RPF file entry not found: " + safeEntry);

                if (entry.GetFileSize() > security.MaxInspectionFileBytes)
                    throw new InvalidOperationException(
                        $"Entry '{entry.Path}' ({entry.GetFileSize():N0} bytes) exceeds inspection cap ({security.MaxInspectionFileBytes:N0} bytes).");

                var owner = entry.File ?? rpf;
                var data = owner.ExtractFile(entry);
                if (data == null)
                    throw new InvalidDataException("Failed to extract entry data: " + (owner.LastError ?? entry.Path));

                byte[] packed = null;
                if (includeResourceHeader)
                {
                    if (entry is RpfResourceFileEntry re)
                    {
                        packed = ResourceBuilder.AddResourceHeader(re, ResourceBuilder.Compress(data));
                    }
                    else
                    {
                        packed = data;
                    }
                }

                return (entry, data, packed);
            }, ct).ConfigureAwait(false);
        }

        public async Task<ArchiveExtractionResultDto> ExtractFileAsync(
            string archivePath,
            string entryPath,
            string outputDirectory,
            bool rawMode = false,
            CancellationToken ct = default)
        {
            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            var safeEntry = McpSecurityPolicy.ValidateArchiveEntryPath(entryPath, allowEmpty: false);
            var safeOutDir = security.ValidateFileSystemPath(outputDirectory, mustExist: false, expectDirectory: true);

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var entry = FindEntry(rpf, safeEntry) as RpfFileEntry
                    ?? throw new FileNotFoundException("RPF file entry not found: " + safeEntry);

                Directory.CreateDirectory(safeOutDir);
                var result = new ArchiveExtractionResultDto
                {
                    ArchivePath = rpf.GetPhysicalFilePath(),
                    OutputDirectory = safeOutDir,
                    MatchedCount = 1
                };

                ExtractSingleEntry(rpf, entry, safeOutDir, rawMode, result);
                return result;
            }, ct).ConfigureAwait(false);
        }

        public async Task<ArchiveExtractionResultDto> ExtractDirectoryAsync(
            string archivePath,
            string directoryPath,
            string outputDirectory,
            bool rawMode = false,
            CancellationToken ct = default)
        {
            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            var safeOutDir = security.ValidateFileSystemPath(outputDirectory, mustExist: false, expectDirectory: true);

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var dir = ResolveDirectory(rpf, directoryPath)
                    ?? throw new DirectoryNotFoundException("RPF directory not found: " + (directoryPath ?? "/"));

                Directory.CreateDirectory(safeOutDir);
                var files = new List<RpfFileEntry>();
                CollectDirectoryFiles(dir, files, ct);

                if (files.Count > security.MaxExtractFileCount)
                    throw new InvalidOperationException(
                        $"Directory contains {files.Count} files, exceeding extraction limit of {security.MaxExtractFileCount}.");

                var result = new ArchiveExtractionResultDto
                {
                    ArchivePath = rpf.GetPhysicalFilePath(),
                    OutputDirectory = safeOutDir,
                    MatchedCount = files.Count
                };

                foreach (var fe in files)
                {
                    ct.ThrowIfCancellationRequested();
                    if (result.TotalBytesWritten > security.MaxExtractBytes)
                    {
                        result.Errors.Add($"Stopped extraction: byte limit {security.MaxExtractBytes:N0} exceeded.");
                        break;
                    }
                    ExtractSingleEntry(rpf, fe, safeOutDir, rawMode, result);
                }

                return result;
            }, ct).ConfigureAwait(false);
        }

        public async Task<ArchiveComparisonDto> CompareArchivesAsync(
            string leftArchivePath,
            string rightArchivePath,
            bool computeContentHashes = false,
            string pathFilter = null,
            CancellationToken ct = default)
        {
            var leftRpf = await EnsureArchiveOpenAsync(leftArchivePath, ct).ConfigureAwait(false);
            var rightRpf = await EnsureArchiveOpenAsync(rightArchivePath, ct).ConfigureAwait(false);

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var leftEntries = EnumerateAllFileEntries(leftRpf)
                    .Where(e => string.IsNullOrWhiteSpace(pathFilter) || (e.Path ?? e.Name).IndexOf(pathFilter, StringComparison.OrdinalIgnoreCase) >= 0)
                    .GroupBy(e => NormalizeRelative(leftRpf, e.Path), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                var rightEntries = EnumerateAllFileEntries(rightRpf)
                    .Where(e => string.IsNullOrWhiteSpace(pathFilter) || (e.Path ?? e.Name).IndexOf(pathFilter, StringComparison.OrdinalIgnoreCase) >= 0)
                    .GroupBy(e => NormalizeRelative(rightRpf, e.Path), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                var dto = new ArchiveComparisonDto
                {
                    LeftArchivePath = leftRpf.GetPhysicalFilePath(),
                    RightArchivePath = rightRpf.GetPhysicalFilePath(),
                    LeftEntryCount = leftEntries.Count,
                    RightEntryCount = rightEntries.Count
                };

                foreach (var kv in rightEntries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!leftEntries.ContainsKey(kv.Key))
                    {
                        dto.AddedInRight.Add(new ArchiveDiffItemDto
                        {
                            Path = kv.Key,
                            Kind = GetEntryKind(kv.Value),
                            RightSizeBytes = kv.Value.GetFileSize(),
                            SizeDeltaBytes = kv.Value.GetFileSize()
                        });
                    }
                }

                foreach (var kv in leftEntries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!rightEntries.TryGetValue(kv.Key, out var rightEntry))
                    {
                        dto.RemovedFromLeft.Add(new ArchiveDiffItemDto
                        {
                            Path = kv.Key,
                            Kind = GetEntryKind(kv.Value),
                            LeftSizeBytes = kv.Value.GetFileSize(),
                            SizeDeltaBytes = -kv.Value.GetFileSize()
                        });
                        continue;
                    }

                    var leftSize = kv.Value.GetFileSize();
                    var rightSize = rightEntry.GetFileSize();
                    string leftHash = null;
                    string rightHash = null;
                    var isDifferent = leftSize != rightSize;

                    if (computeContentHashes && leftSize <= 16L * 1024 * 1024 && rightSize <= 16L * 1024 * 1024)
                    {
                        var lData = (kv.Value.File ?? leftRpf).ExtractFile(kv.Value);
                        var rData = (rightEntry.File ?? rightRpf).ExtractFile(rightEntry);
                        if (lData != null && rData != null)
                        {
                            leftHash = Convert.ToHexString(SHA256.HashData(lData)).ToLowerInvariant();
                            rightHash = Convert.ToHexString(SHA256.HashData(rData)).ToLowerInvariant();
                            isDifferent = !string.Equals(leftHash, rightHash, StringComparison.Ordinal);
                        }
                    }

                    if (isDifferent)
                    {
                        dto.Modified.Add(new ArchiveDiffItemDto
                        {
                            Path = kv.Key,
                            Kind = GetEntryKind(rightEntry),
                            LeftSizeBytes = leftSize,
                            RightSizeBytes = rightSize,
                            SizeDeltaBytes = rightSize - leftSize,
                            LeftSha256 = leftHash,
                            RightSha256 = rightHash
                        });
                    }
                    else
                    {
                        dto.IdenticalCount++;
                    }
                }

                return dto;
            }, ct).ConfigureAwait(false);
        }

        public async Task<ArchiveAnalysisDto> AnalyzeArchiveAsync(string archivePath, int topLargestCount = 15, CancellationToken ct = default)
        {
            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            var physicalPath = rpf.GetPhysicalFilePath();

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var childMap = BuildChildArchiveMap(rpf);
                var info = BuildArchiveInfo(rpf, physicalPath);
                var analysis = new ArchiveAnalysisDto
                {
                    Info = info
                };

                try
                {
                    analysis.DefragmentedEstimateBytes = rpf.GetDefragmentedFileSize(true);
                    analysis.ReclaimableBytes = Math.Max(0, info.FileSizeBytes - analysis.DefragmentedEstimateBytes);
                }
                catch
                {
                    analysis.DefragmentedEstimateBytes = info.FileSizeBytes;
                    analysis.ReclaimableBytes = 0;
                }

                foreach (var archive in EnumerateAllArchives(rpf))
                {
                    var enc = archive.Encryption.ToString();
                    analysis.EncryptionCounts[enc] = analysis.EncryptionCounts.TryGetValue(enc, out var c) ? c + 1 : 1;
                    if (!RpfFile.IsValidEncryption(archive, recursive: false))
                    {
                        analysis.Warnings.Add($"Archive '{archive.Path}' uses encryption '{enc}' which is not directly writable without unlocking.");
                    }
                }

                var allFiles = EnumerateAllFileEntries(rpf).ToList();
                foreach (var fe in allFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    var ext = Path.GetExtension(fe.Name ?? string.Empty).ToLowerInvariant();
                    if (string.IsNullOrEmpty(ext)) ext = "(none)";
                    var size = fe.GetFileSize();
                    analysis.TotalLogicalFileBytes += size;
                    analysis.ExtensionCounts[ext] = analysis.ExtensionCounts.TryGetValue(ext, out var ec) ? ec + 1 : 1;
                    analysis.ExtensionBytes[ext] = analysis.ExtensionBytes.TryGetValue(ext, out var eb) ? eb + size : size;

                    var cat = ClassifyExtensionCategory(ext);
                    analysis.CategoryCounts[cat] = analysis.CategoryCounts.TryGetValue(cat, out var cc) ? cc + 1 : 1;
                }

                analysis.LargestFiles = allFiles
                    .OrderByDescending(f => f.GetFileSize())
                    .Take(Math.Clamp(topLargestCount, 1, 100))
                    .Select(f => ToEntryDto(rpf, f, childMap))
                    .ToList();

                if (analysis.ReclaimableBytes > 1024 * 1024)
                {
                    analysis.Warnings.Add($"Fragmentation detected: ~{analysis.ReclaimableBytes / (1024.0 * 1024.0):F2} MiB can be reclaimed via defragmentation.");
                }

                return analysis;
            }, ct).ConfigureAwait(false);
        }

        public async Task<ArchiveValidationResultDto> ValidateArchiveAsync(string archivePath, int maxPayloadSamples = 64, CancellationToken ct = default)
        {
            var fullPath = security.ValidateFileSystemPath(
                string.IsNullOrWhiteSpace(archivePath) ? activeArchivePath : archivePath,
                mustExist: true);

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                RpfKeyInitializer.EnsureLoaded(gtaPath, gtaGen9, out _, out _);
                var result = new ArchiveValidationResultDto { ArchivePath = fullPath };
                var scanErrors = new List<string>();

                RpfFile rpf;
                try
                {
                    rpf = new RpfFile(fullPath, Path.GetFileName(fullPath));
                    rpf.ScanStructure(_ => { }, err => { if (!string.IsNullOrWhiteSpace(err)) scanErrors.Add(err); });
                }
                catch (Exception ex)
                {
                    result.IsValid = false;
                    result.Errors.Add("Failed to scan RPF structure: " + ex.Message);
                    return result;
                }

                result.Encryption = rpf.Encryption.ToString();
                if (rpf.Root == null || rpf.AllEntries == null || rpf.LastException != null)
                {
                    result.IsValid = false;
                    result.Errors.Add(rpf.LastException?.Message ?? rpf.LastError ?? "RPF root or entry table could not be read.");
                    result.Errors.AddRange(scanErrors);
                    return result;
                }

                if (scanErrors.Count > 0)
                {
                    result.Warnings.AddRange(scanErrors.Take(32));
                }

                var archives = EnumerateAllArchives(rpf).ToList();
                result.ArchivesScanned = archives.Count;

                var candidates = new List<RpfFileEntry>();
                foreach (var arch in archives)
                {
                    ct.ThrowIfCancellationRequested();
                    if (arch.AllEntries == null)
                    {
                        result.Errors.Add($"Nested archive '{arch.Path}' has unreadable entry table.");
                        continue;
                    }
                    result.EntriesChecked += arch.AllEntries.Count;
                    foreach (var fe in arch.AllEntries.OfType<RpfFileEntry>())
                    {
                        if (fe.NameLower != null && fe.NameLower.EndsWith(".rpf", StringComparison.Ordinal)) continue;
                        if (fe.GetFileSize() > 0 && fe.GetFileSize() <= 8L * 1024 * 1024)
                            candidates.Add(fe);
                    }
                }

                long sampledBytes = 0;
                const long maxSampleBytes = 32L * 1024 * 1024;
                foreach (var fe in candidates.OrderBy(e => e.GetFileSize()).Take(Math.Clamp(maxPayloadSamples, 1, 256)))
                {
                    ct.ThrowIfCancellationRequested();
                    if (sampledBytes + fe.GetFileSize() > maxSampleBytes) break;
                    if (fe.IsEncrypted && !RpfKeyInitializer.AreKeysLoaded)
                    {
                        result.Warnings.Add($"Skipped encrypted payload '{fe.Path}': GTA V decryption keys are not loaded.");
                        continue;
                    }
                    try
                    {
                        var owner = fe.File ?? rpf;
                        var data = owner.ExtractFile(fe);
                        if (data == null)
                        {
                            result.Errors.Add($"Unreadable entry '{fe.Path}': {owner.LastError ?? "null payload"}");
                            continue;
                        }
                        if (fe is RpfBinaryFileEntry bin && bin.FileUncompressedSize > 0 && data.LongLength != bin.FileUncompressedSize)
                        {
                            result.Errors.Add($"Size mismatch on '{fe.Path}': expected {bin.FileUncompressedSize}, got {data.LongLength}.");
                            continue;
                        }
                        result.PayloadsSampled++;
                        sampledBytes += data.LongLength;
                    }
                    catch (Exception ex)
                    {
                        result.Errors.Add($"Extraction error on '{fe.Path}': {ex.Message}");
                    }
                }

                result.SampledBytes = sampledBytes;
                result.IsValid = result.Errors.Count == 0;
                return result;
            }, ct).ConfigureAwait(false);
        }

        public async Task<string> ExportMetadataAsync(string archivePath, string outputPath, string format = "json", CancellationToken ct = default)
        {
            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            var safeOut = security.ValidateFileSystemPath(outputPath, mustExist: false);
            var analysis = await AnalyzeArchiveAsync(rpf.GetPhysicalFilePath(), 25, ct).ConfigureAwait(false);
            var listing = await ListDirectoryAsync(rpf.GetPhysicalFilePath(), null, recursive: true, maxEntries: security.MaxEntriesPerListing, ct).ConfigureAwait(false);

            var dir = Path.GetDirectoryName(safeOut);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            if (string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase))
            {
                var sb = new StringBuilder();
                sb.AppendLine("Kind,Name,RelativePath,Extension,SizeBytes,UncompressedSizeBytes,Encrypted,ResourceVersion");
                foreach (var f in listing.Files)
                {
                    sb.AppendLine(string.Join(",",
                        CsvEscape(f.EntryKind),
                        CsvEscape(f.Name),
                        CsvEscape(f.RelativePath),
                        CsvEscape(f.Extension),
                        f.SizeBytes.ToString(CultureInfo.InvariantCulture),
                        f.UncompressedSizeBytes.ToString(CultureInfo.InvariantCulture),
                        f.IsEncrypted ? "true" : "false",
                        f.ResourceVersion?.ToString(CultureInfo.InvariantCulture) ?? string.Empty));
                }
                await File.WriteAllTextAsync(safeOut, sb.ToString(), new UTF8Encoding(false), ct).ConfigureAwait(false);
            }
            else
            {
                var payload = new
                {
                    exportedUtc = DateTime.UtcNow,
                    analysis,
                    totalDirectories = listing.TotalDirectories,
                    totalFiles = listing.TotalFiles,
                    truncated = listing.Truncated,
                    files = listing.Files
                };
                var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
                await File.WriteAllTextAsync(safeOut, json, new UTF8Encoding(false), ct).ConfigureAwait(false);
            }

            return safeOut;
        }

        public async Task<BackupMetadataDto> CreateBackupAsync(string archivePath, string backupDirectory = null, string reason = "manual", CancellationToken ct = default)
        {
            var fullArchive = security.ValidateFileSystemPath(
                string.IsNullOrWhiteSpace(archivePath) ? activeArchivePath : archivePath,
                mustExist: true);

            var targetDir = string.IsNullOrWhiteSpace(backupDirectory)
                ? Path.Combine(Path.GetDirectoryName(fullArchive) ?? Path.GetTempPath(), ".rpfwalker-backups")
                : security.ValidateFileSystemPath(backupDirectory, mustExist: false, expectDirectory: true);

            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                Directory.CreateDirectory(targetDir);
                var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                var id = Guid.NewGuid().ToString("N")[..8];
                var baseName = Path.GetFileName(fullArchive);
                var backupFile = Path.Combine(targetDir, $"{baseName}.{stamp}.{id}.bak");
                var manifestFile = backupFile + ".json";

                using (var src = new FileStream(fullArchive, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var dst = new FileStream(backupFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    src.CopyTo(dst, 1024 * 1024);
                    dst.Flush(true);
                }

                string hash;
                using (var fs = File.OpenRead(backupFile))
                {
                    hash = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
                }

                var meta = new BackupMetadataDto
                {
                    BackupId = id,
                    SourceArchivePath = fullArchive,
                    BackupFilePath = backupFile,
                    ManifestPath = manifestFile,
                    SizeBytes = new FileInfo(backupFile).Length,
                    Sha256 = hash,
                    CreatedUtc = DateTime.UtcNow,
                    Reason = reason ?? "manual"
                };

                File.WriteAllText(manifestFile, JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                return meta;
            }, ct).ConfigureAwait(false);
        }

        public async Task<ArchiveValidationResultDto> RestoreBackupAsync(string backupFilePath, string targetArchivePath = null, CancellationToken ct = default)
        {
            var fullBackup = security.ValidateFileSystemPath(backupFilePath, mustExist: true);
            var manifestPath = fullBackup + ".json";
            BackupMetadataDto manifest = null;
            if (File.Exists(manifestPath))
            {
                manifest = JsonSerializer.Deserialize<BackupMetadataDto>(await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false));
            }

            var destination = !string.IsNullOrWhiteSpace(targetArchivePath)
                ? security.ValidateFileSystemPath(targetArchivePath, mustExist: false)
                : (!string.IsNullOrWhiteSpace(manifest?.SourceArchivePath)
                    ? security.ValidateFileSystemPath(manifest.SourceArchivePath, mustExist: false)
                    : throw new ArgumentException("Target archive path is required when backup manifest is absent."));

            using (await writeCoordinator.AcquireWriteLockAsync(destination, ct).ConfigureAwait(false))
            {
                await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (!string.IsNullOrWhiteSpace(manifest?.Sha256))
                    {
                        using var fs = File.OpenRead(fullBackup);
                        var actual = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
                        if (!string.Equals(actual, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException($"Backup checksum mismatch. Expected {manifest.Sha256}, actual {actual}.");
                    }

                    using var src = new FileStream(fullBackup, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var dst = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
                    src.CopyTo(dst, 1024 * 1024);
                    dst.Flush(true);
                }, ct).ConfigureAwait(false);

                openArchives.TryRemove(destination, out _);
                return await ValidateArchiveAsync(destination, 32, ct).ConfigureAwait(false);
            }
        }

        public async Task<PendingOperationPlan> CreateArchiveChangePlanAsync(
            string archivePath,
            IReadOnlyList<PlannedChangeItem> changes,
            string summary = null,
            CancellationToken ct = default)
        {
            if (changes == null || changes.Count == 0)
                throw new ArgumentException("At least one planned change is required.");

            var rpf = await EnsureArchiveOpenAsync(archivePath, ct).ConfigureAwait(false);
            var physicalPath = rpf.GetPhysicalFilePath();

            var validatedChanges = new List<PlannedChangeItem>();
            var affected = new List<string>();

            foreach (var item in changes)
            {
                ct.ThrowIfCancellationRequested();
                var action = (item.Action ?? string.Empty).Trim().ToLowerInvariant();
                if (action is not ("add" or "replace" or "delete" or "mkdir" or "rename" or "defrag"))
                    throw new ArgumentException("Unsupported change action: " + item.Action);

                string safeSource = string.Empty;
                long sourceSize = 0;
                if (action is "add" or "replace")
                {
                    safeSource = security.ValidateFileSystemPath(item.SourceLocalPath, mustExist: true);
                    sourceSize = new FileInfo(safeSource).Length;
                }

                var safeTarget = action == "defrag"
                    ? string.Empty
                    : McpSecurityPolicy.ValidateArchiveEntryPath(item.TargetEntryPath, allowEmpty: action is "add" or "mkdir");

                if (action is "replace" or "delete" or "rename")
                {
                    if (FindEntry(rpf, safeTarget) == null)
                        throw new FileNotFoundException($"Target entry does not exist in archive: {safeTarget}");
                }

                validatedChanges.Add(new PlannedChangeItem
                {
                    Action = action,
                    TargetEntryPath = safeTarget,
                    SourceLocalPath = safeSource,
                    NewName = item.NewName ?? string.Empty,
                    SourceSizeBytes = sourceSize,
                    Notes = item.Notes ?? string.Empty
                });
                affected.Add(string.IsNullOrEmpty(safeTarget) ? action : $"{action}: {safeTarget}");
            }

            var plan = new PendingOperationPlan
            {
                OperationType = "archive_modify",
                ArchivePath = physicalPath,
                Summary = string.IsNullOrWhiteSpace(summary)
                    ? $"Modify '{Path.GetFileName(physicalPath)}' ({validatedChanges.Count} operations)"
                    : summary,
                AffectedEntries = affected,
                Changes = validatedChanges
            };

            return confirmations.RegisterPlan(plan);
        }

        public async Task<(PendingOperationPlan Plan, ArchiveValidationResultDto Validation, BackupMetadataDto Backup, string FinalEncryption, int? ArchiveFixScanned, int? ArchiveFixFixed)> ApplyConfirmedPlanAsync(
            string planId,
            bool reencryptNg = false,
            CancellationToken ct = default)
        {
            security.EnsureAccessAllowed(ToolAccessLevel.WriteArchive, "archive_apply_plan");

            var plan = confirmations.GetPlan(planId)
                ?? throw new KeyNotFoundException("Change plan not found: " + planId);

            if (plan.Status != ConfirmationStatus.Approved)
                throw new InvalidOperationException(
                    $"Plan '{planId}' is in status '{plan.Status}'. Explicit user confirmation is required before applying archive changes.");

            if (reencryptNg && !ArchiveDiagnosticsService.CheckArchiveFixAvailable())
                throw new InvalidOperationException("reencrypt_ng=true requires Native ArchiveFix (rpf_native.dll + Cryptokeys tables), which were not found.");

            using (await writeCoordinator.AcquireWriteLockAsync(plan.ArchivePath, ct).ConfigureAwait(false))
            {
                var backup = await CreateBackupAsync(plan.ArchivePath, reason: "plan-" + plan.PlanId, ct: ct).ConfigureAwait(false);
                plan.BackupPath = backup.BackupFilePath;
                plan.BackupSha256 = backup.Sha256;
                plan.BackupCreated = true;

                try
                {
                    await Task.Run(() =>
                    {
                        ct.ThrowIfCancellationRequested();
                        RpfKeyInitializer.EnsureLoaded(gtaPath, gtaGen9, out _, out _);
                        var rpf = LoadAndScanRpf(plan.ArchivePath, ct);

                        if (!RpfFile.IsValidEncryption(rpf, recursive: reencryptNg))
                        {
                            if (!reencryptNg)
                                throw new InvalidOperationException($"Archive '{plan.ArchivePath}' encryption ({rpf.Encryption}) is not writable. Use an OPEN archive or pass reencrypt_ng=true.");

                            if (!RpfFile.EnsureValidEncryption(rpf, _ => true, recursive: true))
                                throw new InvalidOperationException($"Failed to convert archive '{plan.ArchivePath}' (and nested archives) from {rpf.Encryption} to OPEN.");
                        }

                        foreach (var change in plan.Changes)
                        {
                            ct.ThrowIfCancellationRequested();
                            switch (change.Action)
                            {
                                case "add":
                                {
                                    var dir = ResolveDirectory(rpf, change.TargetEntryPath)
                                        ?? throw new DirectoryNotFoundException("Target RPF folder not found: " + change.TargetEntryPath);
                                    var fileName = string.IsNullOrWhiteSpace(change.NewName)
                                        ? Path.GetFileName(change.SourceLocalPath)
                                        : change.NewName;
                                    var bytes = File.ReadAllBytes(change.SourceLocalPath);
                                    RpfFile.CreateFile(dir, fileName, bytes, true, true);
                                    break;
                                }
                                case "replace":
                                {
                                    var entry = FindEntry(rpf, change.TargetEntryPath) as RpfFileEntry
                                        ?? throw new FileNotFoundException("RPF entry not found: " + change.TargetEntryPath);
                                    var bytes = File.ReadAllBytes(change.SourceLocalPath);
                                    RpfFile.CreateFile(entry.Parent, entry.Name, bytes, true, true);
                                    break;
                                }
                                case "delete":
                                {
                                    var entry = FindEntry(rpf, change.TargetEntryPath)
                                        ?? throw new FileNotFoundException("RPF entry not found: " + change.TargetEntryPath);
                                    RpfFile.DeleteEntry(entry);
                                    break;
                                }
                                case "mkdir":
                                {
                                    var dir = ResolveDirectory(rpf, change.TargetEntryPath)
                                        ?? throw new DirectoryNotFoundException("Parent RPF folder not found: " + change.TargetEntryPath);
                                    if (string.IsNullOrWhiteSpace(change.NewName))
                                        throw new ArgumentException("mkdir requires newName.");
                                    RpfFile.CreateDirectory(dir, change.NewName);
                                    break;
                                }
                                case "rename":
                                {
                                    var entry = FindEntry(rpf, change.TargetEntryPath)
                                        ?? throw new FileNotFoundException("RPF entry not found: " + change.TargetEntryPath);
                                    if (string.IsNullOrWhiteSpace(change.NewName))
                                        throw new ArgumentException("rename requires newName.");
                                    RpfFile.RenameEntry(entry, change.NewName);
                                    break;
                                }
                                case "defrag":
                                {
                                    RpfFile.Defragment(rpf, null, recursive: true);
                                    break;
                                }
                            }
                        }
                    }, ct).ConfigureAwait(false);

                    openArchives.TryRemove(plan.ArchivePath, out _);

                    int? fixScanned = null;
                    int? fixFixed = null;
                    if (reencryptNg)
                    {
                        var fixRes = await Task.Run(() => NativeArchiveFix.FixCancellable(plan.ArchivePath, ct), ct).ConfigureAwait(false);
                        fixScanned = fixRes.Scanned;
                        fixFixed = fixRes.Fixed;
                    }

                    var validation = await ValidateArchiveAsync(plan.ArchivePath, 32, ct).ConfigureAwait(false);
                    if (!validation.IsValid)
                    {
                        // Automatic rollback from verified backup!
                        await RestoreBackupInternalNoLockAsync(backup.BackupFilePath, plan.ArchivePath, ct).ConfigureAwait(false);
                        var err = "Post-mutation validation failed; archive was rolled back from backup: " + string.Join("; ", validation.Errors);
                        confirmations.MarkFailed(plan.PlanId, err);
                        throw new InvalidDataException(err);
                    }

                    await OpenArchiveAsync(plan.ArchivePath, ct).ConfigureAwait(false);
                    var finalEncryption = validation.Encryption ?? "UNKNOWN";
                    confirmations.MarkApplied(plan.PlanId, $"Applied {plan.Changes.Count} changes (encryption={finalEncryption}); validated OK. Backup: {backup.BackupFilePath}");
                    return (plan, validation, backup, finalEncryption, fixScanned, fixFixed);
                }
                catch
                {
                    openArchives.TryRemove(plan.ArchivePath, out _);
                    if (plan.Status != ConfirmationStatus.Failed)
                    {
                        try
                        {
                            await RestoreBackupInternalNoLockAsync(backup.BackupFilePath, plan.ArchivePath, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch { }
                        confirmations.MarkFailed(plan.PlanId, "Mutation failed and rolled back to backup: " + backup.BackupFilePath);
                    }
                    throw;
                }
            }
        }

        private static Task RestoreBackupInternalNoLockAsync(string backupFile, string destination, CancellationToken ct)
        {
            return Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                using var src = new FileStream(backupFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var dst = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
                src.CopyTo(dst, 1024 * 1024);
                dst.Flush(true);
            }, ct);
        }

        internal static RpfFile LoadAndScanRpf(string fullPath, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var rpf = new RpfFile(fullPath, Path.GetFileName(fullPath));
            rpf.ScanStructure(_ => { }, _ => { });
            if (rpf.Root == null || rpf.AllEntries == null)
            {
                throw new InvalidDataException(
                    "Failed to read RPF archive structure: " + (rpf.LastException?.Message ?? rpf.LastError ?? "bad keys or corrupt archive"),
                    rpf.LastException);
            }
            return rpf;
        }

        internal static IEnumerable<RpfFile> EnumerateAllArchives(RpfFile root)
        {
            if (root == null) yield break;
            var stack = new Stack<RpfFile>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                yield return cur;
                if (cur.Children == null) continue;
                for (var i = cur.Children.Count - 1; i >= 0; i--)
                {
                    if (cur.Children[i] != null) stack.Push(cur.Children[i]);
                }
            }
        }

        internal static IEnumerable<RpfFileEntry> EnumerateAllFileEntries(RpfFile root)
        {
            foreach (var arch in EnumerateAllArchives(root))
            {
                if (arch.AllEntries == null) continue;
                foreach (var entry in arch.AllEntries)
                {
                    if (entry is RpfFileEntry fe) yield return fe;
                }
            }
        }

        internal static Dictionary<RpfFileEntry, RpfFile> BuildChildArchiveMap(RpfFile root)
        {
            var map = new Dictionary<RpfFileEntry, RpfFile>();
            foreach (var arch in EnumerateAllArchives(root))
            {
                if (arch.Children == null) continue;
                foreach (var child in arch.Children)
                {
                    if (child?.ParentFileEntry != null)
                        map[child.ParentFileEntry] = child;
                }
            }
            return map;
        }

        internal static RpfDirectoryEntry ResolveDirectory(RpfFile root, string directoryPath)
        {
            if (root?.Root == null) return null;
            if (string.IsNullOrWhiteSpace(directoryPath) || directoryPath.Trim() is "/" or "\\")
                return root.Root;

            var target = NormalizeMatchPath(directoryPath);
            var rootName = (root.Name ?? string.Empty).ToLowerInvariant();
            if (target == rootName) return root.Root;

            foreach (var arch in EnumerateAllArchives(root))
            {
                if (arch.Root != null)
                {
                    var archRootPath = NormalizeMatchPath(arch.Root.Path);
                    var archRel = NormalizeRelative(root, arch.Root.Path).ToLowerInvariant();
                    if (archRootPath == target || archRel == target) return arch.Root;
                }
                if (arch.AllEntries == null) continue;
                foreach (var dir in arch.AllEntries.OfType<RpfDirectoryEntry>())
                {
                    var dp = NormalizeMatchPath(dir.Path);
                    var rel = NormalizeRelative(root, dir.Path).ToLowerInvariant();
                    if (dp == target || rel == target) return dir;
                }
            }

            // Also allow entering a nested .rpf path directly as a directory
            var childMap = BuildChildArchiveMap(root);
            foreach (var kv in childMap)
            {
                var fp = NormalizeMatchPath(kv.Key.Path);
                var rel = NormalizeRelative(root, kv.Key.Path).ToLowerInvariant();
                if (fp == target || rel == target) return kv.Value.Root;
            }

            return null;
        }

        internal static RpfEntry FindEntry(RpfFile root, string entryPath)
        {
            if (root == null || string.IsNullOrWhiteSpace(entryPath)) return null;
            var target = NormalizeMatchPath(entryPath);

            foreach (var arch in EnumerateAllArchives(root))
            {
                if (arch.AllEntries == null) continue;
                foreach (var entry in arch.AllEntries)
                {
                    var ep = NormalizeMatchPath(entry.Path);
                    var rel = NormalizeRelative(root, entry.Path).ToLowerInvariant();
                    if (ep == target || rel == target) return entry;
                }
            }
            return null;
        }

        private static void CollectDirectoryFiles(RpfDirectoryEntry dir, List<RpfFileEntry> output, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (dir.Files != null) output.AddRange(dir.Files);
            if (dir.Directories != null)
            {
                foreach (var sub in dir.Directories)
                    CollectDirectoryFiles(sub, output, ct);
            }
        }

        private void ExtractSingleEntry(RpfFile root, RpfFileEntry entry, string outputDir, bool rawMode, ArchiveExtractionResultDto result)
        {
            try
            {
                var owner = entry.File ?? root;
                var data = owner.ExtractFile(entry);
                if (data == null)
                {
                    result.Errors.Add($"{entry.Path}: extraction returned null ({owner.LastError})");
                    return;
                }
                if (!rawMode && entry is RpfResourceFileEntry re)
                {
                    data = ResourceBuilder.AddResourceHeader(re, ResourceBuilder.Compress(data));
                }

                var rel = NormalizeRelative(root, entry.Path);
                if (string.IsNullOrWhiteSpace(rel)) rel = entry.Name;
                var targetPath = McpSecurityPolicy.CombineSafeOutputPath(outputDir, rel);
                var targetDir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);
                File.WriteAllBytes(targetPath, data);
                result.WrittenFiles.Add(targetPath);
                result.ExtractedCount++;
                result.TotalBytesWritten += data.LongLength;
            }
            catch (Exception ex)
            {
                result.Errors.Add($"{entry.Path}: {ex.Message}");
            }
        }

        private static ArchiveInfoDto BuildArchiveInfo(RpfFile rpf, string physicalPath)
        {
            var nested = EnumerateAllArchives(rpf)
                .Skip(1)
                .Select(a => NormalizeRelative(rpf, a.Path))
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToList();

            return new ArchiveInfoDto
            {
                Name = rpf.Name,
                Path = physicalPath ?? rpf.FilePath,
                FileSizeBytes = rpf.FileSize,
                Version = rpf.Version,
                Encryption = rpf.Encryption.ToString(),
                IsAesEncrypted = rpf.IsAESEncrypted,
                IsWritableEncryption = RpfFile.IsValidEncryption(rpf, recursive: false),
                EntryCount = rpf.EntryCount,
                FileCount = (int)rpf.TotalFileCount,
                FolderCount = (int)rpf.TotalFolderCount,
                ResourceCount = (int)rpf.TotalResourceCount,
                BinaryCount = (int)rpf.TotalBinaryFileCount,
                GrandTotalRpfCount = (int)rpf.GrandTotalRpfCount,
                GrandTotalFileCount = (int)rpf.GrandTotalFileCount,
                GrandTotalFolderCount = (int)rpf.GrandTotalFolderCount,
                NestedArchives = nested,
                LastError = rpf.LastError
            };
        }

        internal static ArchiveEntryDto ToEntryDto(RpfFile root, RpfEntry entry, Dictionary<RpfFileEntry, RpfFile> childMap)
        {
            var dto = new ArchiveEntryDto
            {
                Name = entry.Name ?? string.Empty,
                Path = entry.Path ?? entry.Name ?? string.Empty,
                RelativePath = NormalizeRelative(root, entry.Path ?? entry.Name ?? string.Empty),
                Extension = Path.GetExtension(entry.Name ?? string.Empty).ToLowerInvariant(),
                OwnerArchivePath = entry.File?.Path ?? root?.Name ?? string.Empty
            };

            if (entry is RpfDirectoryEntry dir)
            {
                dto.EntryKind = "directory";
                dto.DirectoryChildCount = (dir.Directories?.Count ?? 0) + (dir.Files?.Count ?? 0);
            }
            else if (entry is RpfResourceFileEntry re)
            {
                dto.EntryKind = "resource";
                dto.SizeBytes = re.GetFileSize();
                dto.UncompressedSizeBytes = re.GetFileSize();
                dto.IsEncrypted = re.IsEncrypted;
                dto.ResourceVersion = (uint)re.Version;
                dto.SystemSizeBytes = re.SystemSize;
                dto.GraphicsSizeBytes = re.GraphicsSize;
            }
            else if (entry is RpfBinaryFileEntry be)
            {
                dto.EntryKind = (be.Name != null && be.Name.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase)) ||
                    (childMap != null && childMap.ContainsKey(be))
                    ? "nested_rpf"
                    : "binary";
                dto.SizeBytes = be.GetFileSize();
                dto.UncompressedSizeBytes = be.FileUncompressedSize;
                dto.IsEncrypted = be.IsEncrypted;
            }
            else if (entry is RpfFileEntry fe)
            {
                dto.EntryKind = "file";
                dto.SizeBytes = fe.GetFileSize();
                dto.IsEncrypted = fe.IsEncrypted;
            }

            return dto;
        }

        internal static string NormalizeRelative(RpfFile root, string entryPath)
        {
            if (string.IsNullOrWhiteSpace(entryPath)) return string.Empty;
            var clean = entryPath.Replace('/', '\\').Trim('\\');
            var rootName = (root?.Name ?? string.Empty).Trim('\\');
            if (!string.IsNullOrEmpty(rootName))
            {
                if (clean.Equals(rootName, StringComparison.OrdinalIgnoreCase)) return string.Empty;
                if (clean.StartsWith(rootName + "\\", StringComparison.OrdinalIgnoreCase))
                    return clean[(rootName.Length + 1)..];
            }
            return clean;
        }

        private static string NormalizeMatchPath(string path) =>
            (path ?? string.Empty).Trim().Replace('/', '\\').Trim('\\').ToLowerInvariant();

        private static string NormalizeExtensionFilter(string extension)
        {
            if (string.IsNullOrWhiteSpace(extension)) return null;
            var trimmed = extension.Trim().ToLowerInvariant();
            return trimmed.StartsWith('.') ? trimmed : "." + trimmed;
        }

        private static Regex BuildOptionalWildcardRegex(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return null;
            if (query.IndexOf('*') < 0 && query.IndexOf('?') < 0) return null;
            return new Regex("^" + Regex.Escape(query.Trim()).Replace("\\*", ".*").Replace("\\?", ".") + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        private static string GetEntryKind(RpfFileEntry fe) =>
            fe is RpfResourceFileEntry ? "resource" :
            (fe.Name?.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) == true ? "nested_rpf" : "binary");

        private static string ClassifyExtensionCategory(string ext) => ext switch
        {
            ".ydr" or ".ydd" or ".yft" => "Models (YDR/YDD/YFT)",
            ".ytd" or ".dds" or ".png" => "Textures (YTD/DDS)",
            ".ybn" => "Collisions (YBN)",
            ".ymap" or ".ytyp" or ".ymf" => "Map & Archetypes (YMAP/YTYP/YMF)",
            ".ymt" or ".meta" or ".xml" or ".pso" => "Metadata (YMT/XML/META)",
            ".ycd" => "Animations (YCD)",
            ".ypt" => "Particles (YPT)",
            ".ysc" => "Scripts (YSC)",
            ".awc" or ".rel" => "Audio (AWC/REL)",
            ".fxc" => "Shaders (FXC)",
            ".rpf" => "Nested Archives (RPF)",
            _ => "Other"
        };

        private static string CsvEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0
                ? "\"" + s.Replace("\"", "\"\"") + "\""
                : s;
        }
    }
}
